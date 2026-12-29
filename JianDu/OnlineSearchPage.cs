using CoreGraphics;
using Foundation;
using UIKit;
using ReadBox;
using static State;

sealed class OnlineSearchPage : UITableViewController, IUISearchBarDelegate
{
    const string HistoryScope="online";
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

    sealed class Section(string? title,bool isHistory=false)
    {
        public string? Title {get;}=title;
        public bool IsHistory {get;}=isHistory;
        public List<RowItem> Rows {get;}=[];
    }
    record RowItem(string Name,string? Detail,Action? Run,Page.Option[]? Options=null,string? Symbol=null,bool Loading=false,Func<bool,string?>? Adjust=null,string? Hint=null,bool ShowDisclosure=true);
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
            searchBar=new UISearchBar(new CGRect(0,0,320,44)) {
                Text=initialTerm,
                ReturnKeyType=UIReturnKeyType.Search,
                EnablesReturnKeyAutomatically=true,
                SearchBarStyle=UISearchBarStyle.Minimal,
                Delegate=this
            };
            searchBar.AccessibilityIdentifier="discover.searchbar";
            searchBar.SearchTextField.ClearButtonMode=UITextFieldViewMode.WhileEditing;
            UpdateSearchPlaceholder();
            UI.ConfigureSearch(NavigationItem,searchBar,()=>CancelButtonClicked(searchBar));
        }
        runOnAppear=runImmediately;
    }

    void UpdateSearchPlaceholder()
    {
        if(searchBar==null) return;
        searchBar.Placeholder=activeScope==SearchScope.All
            ? $"搜索 {sources.Length} 个书源，按书名或作者"
            : $"搜索 {sources.Length} 个书源，{Screens.ScopeLabel(activeScope)}";
        searchBar.AccessibilityLabel="多书源搜索";
        searchBar.SearchTextField.AccessibilityLabel="多书源搜索";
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
        TableView.AccessibilityCustomRotors=[
            UI.HeadingRotor(
                TableView,
                ()=>sections.Count,
                s=>s>=0 && s<sections.Count && (sections[s].IsHistory || !string.IsNullOrEmpty(sections[s].Title)),
                h=>h is SearchHistoryHeaderView sh ? sh.TitleElement : h)
        ];
        Rebuild();
    }

    public override void ViewWillAppear(bool animated)
    {
        base.ViewWillAppear(animated);
        NavigationController?.SetToolbarHidden(true,false);
        UI.Layout(TableView);
        UpdateSearchPlaceholder();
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

    [Export("searchBar:textDidChange:")]
    public void TextChanged(UISearchBar bar,string searchText)
    {
        if(!searching && categoryUrl==null && string.IsNullOrWhiteSpace(searchText) && hasSearched) {
            hasSearched=false;
            query="";
            filter="";
            Rebuild();
        }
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

    void RunHistoryTerm(string term)
    {
        if(searchBar!=null) {
            searchBar.Text=term;
            searchBar.ResignFirstResponder();
        }
        BeginSearch(term);
    }

    void DeleteHistoryTerm(string term)
    {
        Db.DeleteSearchHistory(HistoryScope,term);
        UI.SuccessHaptic();
        Rebuild();
        UI.Say($"已删除搜索历史，{term}");
    }

    void ConfirmClearHistory()
    {
        this.Ask("确认清空所有搜索历史吗？","清空后将删除多书源搜索的全部历史记录。","清空",()=>{
            Db.ClearSearchHistory(HistoryScope);
            UI.SuccessHaptic();
            Rebuild();
            UI.Say("已清空搜索历史");
        },destructive:true);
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
        if(categoryUrl==null && !string.IsNullOrWhiteSpace(term))
            Db.AddSearchHistory(HistoryScope,term);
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
            if(categoryUrl==null) {
                var history=Db.SearchHistory(HistoryScope);
                if(history.Count>0) {
                    sections.Add(new Section("搜索历史",isHistory:true));
                    foreach(var item in history) {
                        string term=item;
                        AddRow(new RowItem(
                            term,
                            null,
                            ()=>RunHistoryTerm(term),
                            Options:[new Page.Option("删除",()=>DeleteHistoryTerm(term),Destructive:true)],
                            Symbol:"clock.arrow.circlepath",
                            ShowDisclosure:false));
                    }
                }
            }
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
                        sp.Add(Screens.ScopeLabels[n],()=>{activeScope=(SearchScope)n;UpdateSearchPlaceholder();sp.Back();},selected:n==(int)activeScope);
                    }
                })),Symbol:"line.3.horizontal.decrease.circle",Adjust:up=>{
                    int next=Math.Clamp((int)activeScope+(up?1:-1),0,Screens.ScopeLabels.Length-1);
                    if(next==(int)activeScope) return null;
                    activeScope=(SearchScope)next;
                    UpdateSearchPlaceholder();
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
                AddRow(new RowItem("当前搜索范围下无匹配结果",$"已有 {books.Length} 条总结果，轻点切换为「全部」查看",()=>{activeScope=SearchScope.All;UpdateSearchPlaceholder();Rebuild();},Symbol:"arrow.counterclockwise"));
        }

        var shelfIds=Db.Shelf().Select(e=>e.Id).ToHashSet();
        foreach(var hit in shown) {
            var currentHit=hit;
            string bookId=Book.Key(currentHit.Link);
            bool inShelf=shelfIds.Contains(bookId);
            string authorText=string.IsNullOrWhiteSpace(currentHit.Author)?"作者未知":currentHit.Author;
            string introText=string.IsNullOrWhiteSpace(currentHit.Intro)?"无":Screens.TrimIntro(currentHit.Intro);
            string desc=$"{authorText} · {currentHit.Source.Name}\n简介：{introText}";
            var options=new Page.Option[] {
                inShelf
                    ? new("从书架移除",()=>RemoveResultFromShelf(bookId,currentHit.Name),Destructive:true)
                    : new("加入书架",()=>AddResultToShelf(currentHit)),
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
            Rebuild();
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

    void RemoveResultFromShelf(string bookId,string title)
    {
        if(searching) activeTask?.Cancel();
        this.Ask($"移除《{title}》？","将删除本机正文、进度和书签，原文件不受影响。","移除",()=>{
            Screens.RemoveBook(bookId);
            Rebuild();
        },destructive:true);
    }

    public override nint NumberOfSections(UITableView table)=>sections.Count;
    public override nint RowsInSection(UITableView table,nint section)=>sections[(int)section].Rows.Count;
    public override nfloat GetHeightForHeader(UITableView table,nint section)=>
        (sections[(int)section].IsHistory || !string.IsNullOrEmpty(sections[(int)section].Title))
            ? UITableView.AutomaticDimension : 0.01f;
    public override nfloat EstimatedHeightForHeader(UITableView table,nint section)=>
        (sections[(int)section].IsHistory || !string.IsNullOrEmpty(sections[(int)section].Title))
            ? 44 : 0.01f;
    public override UIView GetViewForHeader(UITableView table,nint section)
    {
        var sec=sections[(int)section];
        if(sec.IsHistory) {
            var histHeader=table.DequeueReusableHeaderFooterView("historyHeader") as SearchHistoryHeaderView
                ?? new SearchHistoryHeaderView(new NSString("historyHeader"));
            histHeader.Configure((int)section,ConfirmClearHistory);
            return histHeader;
        }
        var title=sec.Title;
        if(string.IsNullOrEmpty(title)) return null!;
        var header=table.DequeueReusableHeaderFooterView("header") as SectionHeaderView
            ?? new SectionHeaderView(new NSString("header"));
        header.Configure(title,$"search.header.{section}",(int)section);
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
            content.ImageProperties.TintColor=sym=="clock.arrow.circlepath" ? UIColor.SecondaryLabel : UIColor.SystemBlue;
            content.ImageProperties.MaximumSize=new CGSize(22,22);
        }
        cell.ContentConfiguration=content;
        if(item.Loading) {
            var spinner=new UIActivityIndicatorView(UIActivityIndicatorViewStyle.Medium) {IsAccessibilityElement=false};
            spinner.StartAnimating();
            cell.AccessoryView=spinner;
            cell.Accessory=UITableViewCellAccessory.None;
        } else {
            cell.AccessoryView=null;
            cell.Accessory=(item.Run!=null && item.Adjust==null && item.ShowDisclosure)
                ? UITableViewCellAccessory.DisclosureIndicator : UITableViewCellAccessory.None;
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
        return UIContextMenuConfiguration.Create(null,null,_=>UIMenu.Create(options.Select(o=>{
            var act=UIAction.Create(o.Label,null,null,_=>BeginInvokeOnMainThread(o.Run));
            if(o.Destructive) act.Attributes=UIMenuElementAttributes.Destructive;
            return act;
        }).ToArray()));
    }
    public override void RowSelected(UITableView table,NSIndexPath path)
    {
        table.DeselectRow(path,true);
        if(path.Section>=sections.Count || path.Row>=sections[path.Section].Rows.Count) return;
        sections[path.Section].Rows[path.Row].Run?.Invoke();
    }
}
