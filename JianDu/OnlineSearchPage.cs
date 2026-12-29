using CoreGraphics;
using Foundation;
using UIKit;
using ReadBox;
using static State;

sealed class OnlineSearchPage : UITableViewController, IUISearchBarDelegate
{
    readonly Source[] sources;
    readonly Entry? previous;
    readonly string? categoryUrl;
    readonly UISearchBar? searchBar;
    readonly object syncLock=new();
    readonly List<Result> liveBooks=[];
    readonly List<string> liveErrors=[];
    SearchScope activeScope;
    string query;
    string filter="";
    bool searching;
    bool hasSearched;
    bool autoFocused,runOnAppear;
    int finished;
    long lastUiRefresh;
    int refreshScheduled;
    CancellationTokenSource? activeTask;

    sealed class Section(string? title)
    {
        public string? Title {get;}=title;
        public List<RowItem> Rows {get;}=[];
    }
    record RowItem(string Name,string? Detail,Action? Run,Page.Option[]? Options=null,string? Symbol=null,bool Loading=false,Func<bool,string?>? Adjust=null,string? Hint=null);
    readonly List<Section> sections=[];

    public OnlineSearchPage(string title,Source[] sources,string initialTerm,string? category,Entry? previous,SearchScope initialScope,bool runImmediately)
        : base(UITableViewStyle.InsetGrouped)
    {
        Title=title;
        if(category!=null) NavigationItem.BackButtonTitle=title;
        this.sources=sources;
        this.previous=previous;
        this.categoryUrl=category;
        this.activeScope=initialScope;
        this.query=initialTerm;

        if(category==null) {
            searchBar=new UISearchBar(new CGRect(0,0,320,56)) {
                Placeholder=$"搜索 {sources.Length} 个书源（输入书名或作者）",
                Text=initialTerm,
                ReturnKeyType=UIReturnKeyType.Search,
                EnablesReturnKeyAutomatically=true,
                SearchBarStyle=UISearchBarStyle.Minimal,
                Delegate=this
            };
            searchBar.AccessibilityLabel="按书名或作者搜索图书";
            searchBar.AccessibilityIdentifier="discover.searchbar";
            searchBar.SearchTextField.ClearButtonMode=UITextFieldViewMode.WhileEditing;
            UI.ConfigureSearch(NavigationItem,searchBar,()=>CancelButtonClicked(searchBar));
        }
        runOnAppear=runImmediately;
    }

    public override bool AccessibilityPerformEscape()
    {
        searchBar?.ResignFirstResponder();
        activeTask?.Cancel();
        NavigationController?.PopViewController(UI.Animate);
        return true;
    }

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        TableView.KeyboardDismissMode=UIScrollViewKeyboardDismissMode.OnDrag;
        UI.Layout(TableView);
        Rebuild();
    }

    public override void ViewWillAppear(bool animated)
    {
        base.ViewWillAppear(animated);
        NavigationController?.SetToolbarHidden(true,false);
        UI.Layout(TableView);
        Rebuild();
    }

    public override void ViewDidAppear(bool animated)
    {
        base.ViewDidAppear(animated);
        if(runOnAppear) { runOnAppear=false; BeginSearch(query); return; }
        if(!autoFocused && !hasSearched && searchBar!=null) {
            autoFocused=true;
            searchBar.BecomeFirstResponder();
        }
    }

    public override void ViewDidDisappear(bool animated)
    {
        base.ViewDidDisappear(animated);
        if(IsMovingFromParentViewController || NavigationController?.TopViewController!=this)
            activeTask?.Cancel();
    }

    [Export("searchBarSearchButtonClicked:")]
    public void SearchButtonClicked(UISearchBar bar)
    {
        string term=(bar.Text??"").Trim();
        if(term.Length==0) return;
        bar.ResignFirstResponder();
        BeginSearch(term);
    }

    [Export("searchBarCancelButtonClicked:")]
    public void CancelButtonClicked(UISearchBar bar)
    {
        bar.ResignFirstResponder();
        activeTask?.Cancel();
        NavigationController?.PopViewController(UI.Animate);
    }

    void ScheduleRefresh(CancellationToken token)
    {
        long now=Environment.TickCount64;
        if(token.IsCancellationRequested || now-Volatile.Read(ref lastUiRefresh)<350) return;
        if(Interlocked.Exchange(ref refreshScheduled,1)!=0) return;
        BeginInvokeOnMainThread(()=>{
            Volatile.Write(ref lastUiRefresh,Environment.TickCount64);
            Interlocked.Exchange(ref refreshScheduled,0);
            if(!token.IsCancellationRequested && searching && NavigationController?.TopViewController==this) Rebuild();
        });
    }

    async void BeginSearch(string term)
    {
        activeTask?.Cancel();
        using var task=new CancellationTokenSource(TimeSpan.FromSeconds(45));
        activeTask=task;
        var ct=task.Token;

        query=term;
        hasSearched=true;
        searching=true;
        lock(syncLock) { liveBooks.Clear(); liveErrors.Clear(); finished=0; }
        filter="";
        Rebuild();
        UI.Say(string.IsNullOrEmpty(term)?"正在加载":$"正在搜索{term}");

        try {
            var runnable=new List<Source>(sources.Length);
            foreach(var s in sources) {
                if(categoryUrl==null && Online.SearchError(s,term) is string preErr) {
                    lock(syncLock) liveErrors.Add(s.Name+"，"+preErr);
                    Interlocked.Increment(ref finished);
                } else runnable.Add(s);
            }
            if(runnable.Count>0) {
                const int maxConcurrency=16;
                using var gate=new SemaphoreSlim(maxConcurrency);
                using var budget=CancellationTokenSource.CreateLinkedTokenSource(ct);
                budget.CancelAfter(TimeSpan.FromSeconds(25));
                double perSourceSeconds=Math.Clamp(22.0/Math.Ceiling(runnable.Count/(double)maxConcurrency),5,10);
                await Task.WhenAll(runnable.Select(async s=>{
                    try {
                        await gate.WaitAsync(budget.Token).ConfigureAwait(false);
                        try {
                            using var perSource=CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                            perSource.CancelAfter(TimeSpan.FromSeconds(perSourceSeconds));
                            var hits=await Web.Search(s,term,perSource.Token,categoryUrl).ConfigureAwait(false);
                            if(hits.Length>0) {
                                lock(syncLock) { if(!ct.IsCancellationRequested) liveBooks.AddRange(hits); }
                                ScheduleRefresh(ct);
                            }
                        } finally {
                            gate.Release();
                            int count;
                            lock(syncLock) count=ct.IsCancellationRequested ? 0 : Interlocked.Increment(ref finished);
                            if(!ct.IsCancellationRequested && (count==sources.Length || count%3==0))
                                ScheduleRefresh(ct);
                        }
                    } catch(Exception ex) when(!ct.IsCancellationRequested) {
                        lock(syncLock) if(!ct.IsCancellationRequested) liveErrors.Add(s.Name+"，"+(ex is OperationCanceledException?"搜索超时":ex.Message));
                        ScheduleRefresh(ct);
                    }
                }));
            }
            ct.ThrowIfCancellationRequested();
            if(activeTask!=task || NavigationController?.TopViewController!=this || View?.Window==null) return;
            int matched;
            lock(syncLock) matched=liveBooks.Count(b=>b.Matches(query,activeScope));
            UI.SuccessHaptic();
            UI.Say($"搜索完成，共 {matched} 条结果");
        } catch(OperationCanceledException) {
            if(activeTask==task && !ct.IsCancellationRequested) UI.Say("搜索已取消");
        } catch(Exception ex) {
            if(activeTask==task && !ct.IsCancellationRequested) this.Notice("搜索未完成",ex.Message);
        } finally {
            if(activeTask==task) {
                activeTask=null;
                searching=false;
                Rebuild();
            }
        }
    }

    void Rebuild()
    {
        sections.Clear();
        void AddHeader(string title)=>sections.Add(new Section(title));
        void AddRow(RowItem row) {
            if(sections.Count==0) sections.Add(new Section(null));
            sections[^1].Rows.Add(row);
        }

        if(!hasSearched) {
            AddRow(new RowItem("输入书名或作者后点键盘右下角「搜索」",$"将并发搜索 {sources.Length} 个可用书源，当前范围：{Screens.ScopeLabel(activeScope)}",null,Symbol:"magnifyingglass"));
            TableView.ReloadData();
            return;
        }

        Result[] books;
        string[] errors;
        lock(syncLock) { books=liveBooks.ToArray(); errors=liveErrors.ToArray(); }
        var scoped=books.Where(b=>b.Matches(query,activeScope)).ToArray();
        var shown=scoped.Where(b=>(b.Source.Name+b.Author+b.Name).Contains(filter,StringComparison.OrdinalIgnoreCase)).ToArray();

        if(searching) {
            AddHeader(string.IsNullOrEmpty(query)?"正在加载发现内容":$"正在搜索「{query}」");
            AddRow(new RowItem("正在搜索中",$"已完成 {Volatile.Read(ref finished)} / {sources.Length} 个书源，已找到 {shown.Length} 条",null,Loading:true));
        } else {
            if(categoryUrl==null && !string.IsNullOrEmpty(query)) {
                AddRow(new RowItem("搜索范围",Screens.ScopeLabel(activeScope),()=>this.Push(new Page("搜索范围",sp=>{
                    for(int i=0;i<Screens.ScopeLabels.Length;i++) {
                        int n=i;
                        sp.Add(Screens.ScopeLabels[n],()=>{activeScope=(SearchScope)n;sp.Back();},selected:n==(int)activeScope);
                    }
                })),Symbol:"line.3.horizontal.decrease.circle",Adjust:up=>{
                    int next=Math.Clamp((int)activeScope+(up?1:-1),0,Screens.ScopeLabels.Length-1);
                    if(next==(int)activeScope) return null;
                    activeScope=(SearchScope)next;
                    UI.Haptic();
                    BeginInvokeOnMainThread(Rebuild);
                    return Screens.ScopeLabels[next];
                },Hint:"上下轻扫切换全部、按书名或按作者"));
            }
            AddRow(new RowItem("筛选结果",filter==""?"按书源或作者筛选":filter,
                ()=>this.Input("筛选结果","按书源或作者筛选",filter,v=>{filter=v;Rebuild();}),Symbol:"line.3.horizontal.decrease"));
            if(errors.Length>0) AddRow(new RowItem($"{errors.Length} 个书源未完成","轻点查看失败原因",()=>this.Push(new Page("书源提示",r=>{
                foreach(var e in errors) r.Add(e);
            })),Symbol:"exclamationmark.triangle"));
            string scopeSuffix=activeScope==SearchScope.All?"":$"，范围：{Screens.ScopeLabel(activeScope)}";
            AddHeader($"共 {shown.Length} 条结果{scopeSuffix}");
            if(shown.Length==0 && books.Length>0 && activeScope!=SearchScope.All)
                AddRow(new RowItem("当前搜索范围下无匹配结果",$"已有 {books.Length} 条总结果，轻点切换为「全部」查看",()=>{activeScope=SearchScope.All;Rebuild();},Symbol:"arrow.counterclockwise"));
        }

        foreach(var hit in shown) {
            var currentHit=hit;
            string authorText=string.IsNullOrWhiteSpace(currentHit.Author)?"作者未知":currentHit.Author;
            string introText=string.IsNullOrWhiteSpace(currentHit.Intro)?"无":Screens.TrimIntro(currentHit.Intro);
            string desc=$"{authorText} · {currentHit.Source.Name}\n简介：{introText}";
            void AddDirect()=>AddResultToShelf(currentHit);
            var options=new Page.Option[] {
                new("加入书架",AddDirect),
                new("查看详情",()=>OpenOnlineDetail(currentHit))
            };
            AddRow(new RowItem(currentHit.Name,desc,()=>OpenOnlineDetail(currentHit),Options:options,Symbol:"book.closed"));
        }
        TableView.ReloadData();
    }

    void OpenOnlineDetail(Result hit)
    {
        if(searching) activeTask?.Cancel();
        this.Push(Screens.OnlineDetail(hit,previous));
    }

    async void AddResultToShelf(Result hit)
    {
        if(searching) activeTask?.Cancel();
        using var cts=new CancellationTokenSource(TimeSpan.FromSeconds(45));
        NavigationItem.Prompt="正在加入书架";
        UI.Say("正在加入书架");
        try {
            var loaded=await Web.Details(hit,cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            bool already=Db.Shelf().Any(e=>e.Id==loaded.Id);
            await Screens.SaveToShelf(loaded,previous,cts.Token);
            UI.SuccessHaptic();
            UI.Say(already?$"《{loaded.Title}》已在书架中":$"已将《{loaded.Title}》加入书架");
        } catch(OperationCanceledException) {
            UI.Say("操作已取消或超时");
        } catch(Exception ex) {
            this.Notice("加入书架失败",ex.Message);
        } finally {
            NavigationItem.Prompt=null;
        }
    }

    public override nint NumberOfSections(UITableView table)=>sections.Count;
    public override nint RowsInSection(UITableView table,nint section)=>sections[(int)section].Rows.Count;
    public override nfloat GetHeightForHeader(UITableView table,nint section)=>
        string.IsNullOrEmpty(sections[(int)section].Title)?0.01f:UITableView.AutomaticDimension;
    public override nfloat EstimatedHeightForHeader(UITableView table,nint section)=>
        string.IsNullOrEmpty(sections[(int)section].Title)?0.01f:44;
    public override UIView GetViewForHeader(UITableView table,nint section)
    {
        var title=sections[(int)section].Title;
        if(string.IsNullOrEmpty(title)) return null!;
        var header=table.DequeueReusableHeaderFooterView("header") as SectionHeaderView
            ?? new SectionHeaderView(new NSString("header"));
        header.Configure(title,$"search.header.{section}");
        return header;
    }
    public override UITableViewCell GetCell(UITableView table,NSIndexPath path)
    {
        var item=sections[path.Section].Rows[path.Row];
        var cell=item.Adjust!=null
            ? (table.DequeueReusableCell("adjustable") as AdjustableCell ?? new AdjustableCell(UITableViewCellStyle.Default,"adjustable"))
            : (table.DequeueReusableCell("result") ?? new UITableViewCell(UITableViewCellStyle.Default,"result"));
        if(cell is AdjustableCell adj) adj.Adjust=item.Adjust;
        var content=UI.Text(item.Name,item.Detail);
        if(item.Symbol=="book.closed" && !UI.Large && table.Bounds.Width>=360) {
            content.Image=BookArt.Cover("online:"+item.Name,item.Name,null,44f,60f);
            content.ImageProperties.MaximumSize=new CGSize(44,60);
            content.ImageProperties.CornerRadius=6;
        } else if(item.Symbol is {Length:>0} sym && !UI.Large && table.Bounds.Width>=360) {
            content.Image=UIImage.GetSystemImage(sym);
            content.ImageProperties.TintColor=UIColor.SystemBlue;
            content.ImageProperties.MaximumSize=new CGSize(24,24);
        }
        cell.ContentConfiguration=content;
        if(item.Loading) {
            var spinner=new UIActivityIndicatorView(UIActivityIndicatorViewStyle.Medium) {IsAccessibilityElement=false};
            spinner.StartAnimating();
            cell.AccessoryView=spinner;
            cell.Accessory=UITableViewCellAccessory.None;
        } else {
            cell.AccessoryView=null;
            cell.Accessory=(item.Run!=null && item.Adjust==null) ? UITableViewCellAccessory.DisclosureIndicator : UITableViewCellAccessory.None;
        }
        cell.SelectionStyle=item.Run==null?UITableViewCellSelectionStyle.None:UITableViewCellSelectionStyle.Default;
        cell.IsAccessibilityElement=true;
        cell.AccessibilityLabel=item.Name;
        cell.AccessibilityValue=item.Detail;
        cell.AccessibilityHint=item.Hint;
        var traits=item.Run==null?UIAccessibilityTrait.StaticText:UIAccessibilityTrait.Button;
        if(item.Adjust!=null) traits|=UIAccessibilityTrait.Adjustable;
        cell.AccessibilityTraits=traits;
        cell.AccessibilityCustomActions=item.Options?.Select(o=>new UIAccessibilityCustomAction(o.Label,
            (UIAccessibilityCustomActionHandler)(_=>{o.Run();return true;}))).ToArray();
        return cell;
    }
    public override UIContextMenuConfiguration? GetContextMenuConfiguration(UITableView table,NSIndexPath path,CGPoint point)
    {
        if(path.Section>=sections.Count || path.Row>=sections[path.Section].Rows.Count ||
            sections[path.Section].Rows[path.Row].Options is not {} options) return null;
        return UIContextMenuConfiguration.Create(null,null,_=>UIMenu.Create(options.Select(o=>
            UIAction.Create(o.Label,null,null,_=>BeginInvokeOnMainThread(o.Run))).ToArray()));
    }
    public override void RowSelected(UITableView table,NSIndexPath path)
    {
        table.DeselectRow(path,true);
        if(path.Section>=sections.Count || path.Row>=sections[path.Section].Rows.Count) return;
        sections[path.Section].Rows[path.Row].Run?.Invoke();
    }
}
