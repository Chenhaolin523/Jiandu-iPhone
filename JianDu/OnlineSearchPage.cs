using CoreGraphics;
using Foundation;
using UIKit;
using ReadBox;
using static State;

sealed class OnlineSearchPage : UITableViewController, IUISearchBarDelegate
{
    const string HistoryScope="online";
    readonly bool keepHistory;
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
    bool searching,stopped;
    bool hasSearched;
    bool autoFocused,runOnAppear;
    int finished;
    long lastUiRefresh;
    int refreshScheduled;
    // Hits already turned into rows. While a search runs, results only ever grow at the end.
    int consumed;
    HashSet<string> shelfIds=[];
    CancellationTokenSource? activeTask;

    sealed class Section(string? title,bool isHistory=false)
    {
        public string? Title {get;set;}=title;
        public bool IsHistory {get;}=isHistory;
        public List<ListRow> Rows {get;}=[];
    }
    readonly List<Section> sections=[];

    public OnlineSearchPage(string title,Source[] sources,string initialTerm,string? category,Entry? previous,SearchScope initialScope,bool runImmediately,bool keepHistory=false)
        : base(UITableViewStyle.InsetGrouped)
    {
        Title=title;
        if(category!=null) NavigationItem.BackButtonTitle=title;
        this.keepHistory=keepHistory;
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
        searchBar.IsAccessibilityElement=false;
        searchBar.SearchTextField.AccessibilityLabel=keepHistory?"多书源搜索":"搜索图书";
    }

    public override bool AccessibilityPerformEscape()
    {
        searchBar?.ResignFirstResponder();
        StopSearch();
        NavigationController?.PopViewController(UI.Animate);
        return true;
    }

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        TableView.KeyboardDismissMode=UIScrollViewKeyboardDismissMode.OnDrag;
        UI.MakePlain(TableView);
        UI.Layout(TableView);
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
        if(IsMovingFromParentViewController || NavigationController?.TopViewController!=this) StopSearch();
    }

    [Export("searchBar:textDidChange:")]
    public void TextChanged(UISearchBar bar,string searchText)
    {
        if(categoryUrl==null && string.IsNullOrWhiteSpace(searchText) && hasSearched) {
            activeTask?.Cancel();
            activeTask=null;
            searching=false;
            hasSearched=false;
            query="";
            filter="";
            Rebuild();
            UI.ScrollToStart(TableView);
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
        StopSearch();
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

    void DeleteHistoryTerm(string term)=>UI.DeleteHistoryTerm(this,HistoryScope,term,Rebuild);

    void ConfirmClearHistory()
    {
        this.Ask("确认清空所有搜索历史吗？","清空后将删除多书源搜索的全部历史记录。","清空",()=>{
            Db.ClearSearchHistory(HistoryScope);
            UI.SuccessHaptic();
            Rebuild();
            UI.ScrollToStart(TableView);
            UI.Say("已清空搜索历史");
        },destructive:true);
    }

    // Ends a search on purpose, so it is not reported as a timeout.
    void StopSearch()
    {
        stopped=true;
        activeTask?.Cancel();
    }
    void ScheduleRefresh(CancellationToken token)
    {
        long now=Environment.TickCount64;
        if(token.IsCancellationRequested || now-Volatile.Read(ref lastUiRefresh)<350) return;
        if(Interlocked.Exchange(ref refreshScheduled,1)!=0) return;
        BeginInvokeOnMainThread(()=>{
            Volatile.Write(ref lastUiRefresh,Environment.TickCount64);
            Interlocked.Exchange(ref refreshScheduled,0);
            if(!token.IsCancellationRequested && searching && NavigationController?.TopViewController==this) AppendResults();
        });
    }

    async void BeginSearch(string term)
    {
        activeTask?.Cancel();
        using var task=new CancellationTokenSource(TimeSpan.FromSeconds(45));
        activeTask=task;
        stopped=false;
        var ct=task.Token;

        query=term;
        if(keepHistory && !string.IsNullOrWhiteSpace(term))
            Db.AddSearchHistory(HistoryScope,term);
        hasSearched=true;
        searching=true;
        lock(syncLock) { liveBooks.Clear(); liveErrors.Clear(); finished=0; }
        filter="";
        Rebuild();
        UI.ScrollToStart(TableView);
        UI.Say(string.IsNullOrEmpty(term)?"正在加载":$"正在搜索{term}");
        // "12，共 100" while sources answer. Written as 12/100 it would be read as a fraction. Failed sources count as done,
        // and the last one needs no count because the result follows.
        using var voice=new SpokenProgress(()=>{
            int count=Volatile.Read(ref finished);
            return activeTask==task && !ct.IsCancellationRequested && searching && ViewIfLoaded?.Window!=null &&
                PresentedViewController==null && NavigationController?.TopViewController==this && count>0 && count<sources.Length
                ? $"{count}，共 {sources.Length}" : null;
        });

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
                        } finally { gate.Release(); }
                    } catch(Exception ex) when(!ct.IsCancellationRequested) {
                        lock(syncLock) if(!ct.IsCancellationRequested) liveErrors.Add(s.Name+"，"+(ex is OperationCanceledException?"搜索超时":ex.Message));
                        ScheduleRefresh(ct);
                    } finally {
                        // Also reached by a source that ran out of time before its turn.
                        int count;
                        lock(syncLock) count=ct.IsCancellationRequested ? 0 : Interlocked.Increment(ref finished);
                        if(!ct.IsCancellationRequested) {
                            if(count==sources.Length || count%3==0) ScheduleRefresh(ct);
                            BeginInvokeOnMainThread(voice.Changed);
                        }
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
            if(activeTask==task && !stopped) UI.Report("搜索超时，已保留找到的结果");
        } catch(Exception ex) {
            if(activeTask==task && !ct.IsCancellationRequested) this.Notice("搜索未完成",ex.Message);
        } finally {
            if(activeTask==task) {
                activeTask=null;
                searching=false;
                FinishResults();
            }
        }
    }

    // Section 0 holds progress or the result controls, section 1 the results. Both exist from the first moment of
    // a search, so streaming and finishing never replace the rows that VoiceOver, a finger or a switch is on.
    void Rebuild()
    {
        sections.Clear();
        consumed=0;
        shelfIds=Db.ShelfIds();
        if(!hasSearched) {
            var history=keepHistory?Db.SearchHistory(HistoryScope):[];
            if(history.Count>0) {
                var section=new Section("搜索历史",isHistory:true);
                sections.Add(section);
                foreach(var item in history) {
                    string term=item;
                    section.Rows.Add(new(term,null,()=>RunHistoryTerm(term)) {
                        Options=[new("删除",()=>DeleteHistoryTerm(term),true,"trash")],
                        Symbol="clock.arrow.circlepath",QuietSymbol=true,Disclosure=false
                    });
                }
            }
            TableView.ReloadData();
            return;
        }
        sections.Add(new Section(null));
        sections.Add(new Section(null));
        sections[1].Rows.AddRange(NewResults());
        FillControls();
        TableView.ReloadData();
    }
    bool Shown(Result b)=>b.Matches(query,activeScope) &&
        (b.Source.Name+b.Author+b.Name).Contains(filter,StringComparison.OrdinalIgnoreCase);
    ListRow[] NewResults()
    {
        Result[] fresh;
        lock(syncLock) {
            fresh=liveBooks.Skip(consumed).ToArray();
            consumed=liveBooks.Count;
        }
        return fresh.Where(Shown).Select(ResultRow).ToArray();
    }
    // Reading the counts also makes the table finish a pending reload before rows are inserted.
    bool InStep=>View?.Window!=null && sections.Count==2 && TableView.NumberOfSections()==2 &&
        TableView.NumberOfRowsInSection(1)==sections[1].Rows.Count;
    void AppendResults()
    {
        if(!InStep) { Rebuild(); return; }
        var rows=NewResults();
        int start=sections[1].Rows.Count;
        sections[1].Rows.AddRange(rows);
        if(rows.Length>0) UIView.PerformWithoutAnimation(()=>TableView.InsertRows(
            Enumerable.Range(start,rows.Length).Select(i=>NSIndexPath.FromRowSection(i,1)).ToArray(),UITableViewRowAnimation.None));
        FillControls();
        if(searching) ShowControls();
        UpdateHeader();
    }
    void ShowControls()
    {
        var rows=sections[0].Rows;
        for(int i=0;i<rows.Count;i++)
            if(TableView.CellAt(NSIndexPath.FromRowSection(i,0)) is ListCell cell) cell.Show(rows[i],TableView,null,Run);
    }
    void FinishResults()
    {
        if(!InStep) { Rebuild(); return; }
        AppendResults();
        UIView.PerformWithoutAnimation(()=>TableView.ReloadSections(NSIndexSet.FromIndex(0),UITableViewRowAnimation.None));
    }
    void UpdateHeader()
    {
        if(TableView.GetHeaderView(1) is SectionHeaderView header) header.Configure(sections[1].Title??"","search.header.1",1);
    }
    void FillControls()
    {
        string[] errors;
        int total;
        lock(syncLock) { errors=liveErrors.ToArray(); total=liveBooks.Count; }
        int count=sections[1].Rows.Count;
        var rows=sections[0].Rows;
        rows.Clear();
        sections[1].Title=searching
            ? string.IsNullOrEmpty(query)?"发现内容":$"「{query}」的结果"
            : $"共 {count} 条结果"+(activeScope==SearchScope.All?"":$"，范围：{Screens.ScopeLabel(activeScope)}");
        if(searching) {
            rows.Add(new("正在搜索",$"已完成 {Volatile.Read(ref finished)} 个，共 {sources.Length} 个书源，已找到 {count} 条") {Loading=true});
            return;
        }
        if(categoryUrl==null && !string.IsNullOrEmpty(query)) {
            rows.Add(new("搜索范围",Screens.ScopeLabel(activeScope),()=>this.Push(new Page("搜索范围",sp=>{
                for(int i=0;i<Screens.ScopeLabels.Length;i++) {
                    int n=i;
                    sp.Add(Screens.ScopeLabels[n],()=>{activeScope=(SearchScope)n;UpdateSearchPlaceholder();sp.Back();},selected:n==(int)activeScope);
                }
            }))) {Symbol="line.3.horizontal.decrease.circle",Hint="可选全部、按书名或按作者",Adjust=up=>{
                int next=Math.Clamp((int)activeScope+(up?1:-1),0,Screens.ScopeLabels.Length-1);
                if(next==(int)activeScope) return null;
                activeScope=(SearchScope)next;
                UpdateSearchPlaceholder();
                UI.Haptic();
                BeginInvokeOnMainThread(ApplyFilter);
                return Screens.ScopeLabels[next];
            }});
        }
        rows.Add(new("筛选结果",filter==""?"按书源或作者筛选":filter,
            ()=>this.Input("筛选结果","按书源或作者筛选",filter,v=>{filter=v;ApplyFilter();})) {Symbol="line.3.horizontal.decrease"});
        if(errors.Length>0) rows.Add(new($"{errors.Length} 个书源未完成","查看失败原因",()=>this.Push(new Page("书源提示",r=>{
            foreach(var e in errors) r.Add(e);
        }))) {Symbol="exclamationmark.triangle"});
        if(count==0 && total>0 && activeScope!=SearchScope.All)
            rows.Add(new("当前搜索范围下无匹配结果",$"共有 {total} 条结果，可切换为「全部」查看",()=>{
                activeScope=SearchScope.All;
                UpdateSearchPlaceholder();
                ApplyFilter();
            }) {Symbol="arrow.counterclockwise"});
    }
    // Scope and filter change which results show, but not the controls above them, so only results reload.
    void ApplyFilter()
    {
        if(!InStep) { Rebuild(); return; }
        consumed=0;
        sections[1].Rows.Clear();
        sections[1].Rows.AddRange(NewResults());
        int before=sections[0].Rows.Count;
        FillControls();
        bool sameControls=before==sections[0].Rows.Count;
        if(sameControls) ShowControls();
        var changed=NSIndexSet.FromNSRange(sameControls?new NSRange(1,1):new NSRange(0,2));
        UIView.PerformWithoutAnimation(()=>TableView.ReloadSections(changed,UITableViewRowAnimation.None));
        UI.Say($"共 {sections[1].Rows.Count} 条结果",queue:true);
    }
    ListRow ResultRow(Result hit)
    {
        string bookId=Book.Key(hit.Link);
        bool inShelf=shelfIds.Contains(bookId);
        string author=string.IsNullOrWhiteSpace(hit.Author)?"作者未知":hit.Author;
        string intro=string.IsNullOrWhiteSpace(hit.Intro)?"无":Screens.TrimIntro(hit.Intro);
        return new(hit.Name,$"{author} · {hit.Source.Name}\n简介：{intro}",()=>OpenOnlineDetail(hit)) {
            CoverKey="online:"+hit.Name,Badge=inShelf?"已在书架":null,
            Spoken=$"{(inShelf?"已在书架，":"")}{author}，{hit.Source.Name}，简介：{intro}",
            Options=[
                new("查看详情",()=>OpenOnlineDetail(hit),Symbol:"info.circle"),
                inShelf
                    ? new("从书架移除",()=>RemoveResultFromShelf(bookId,hit.Name),true,"trash")
                    : new("加入书架",()=>AddResultToShelf(hit),Symbol:"plus.circle")
            ]
        };
    }

    void OpenOnlineDetail(Result hit)
    {
        StopSearch();
        this.Push(Screens.OnlineDetail(hit,previous));
    }

    async void AddResultToShelf(Result hit)
    {
        StopSearch();
        using var cts=new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var notice=new BusyNotice(this,"正在加入书架");
        try {
            var loaded=await Web.Details(hit,cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            bool already=Db.ShelfPosition(loaded.Id)!=null;
            await Screens.SaveToShelf(loaded,previous,cts.Token);
            Rebuild();
            UI.SuccessHaptic();
            UI.Report(already?$"《{loaded.Title}》已在书架中":$"已将《{loaded.Title}》加入书架");
        } catch(OperationCanceledException) {
            UI.Report("操作超时，请重试");
        } catch(Exception ex) {
            this.Notice("加入书架失败",ex.Message);
        }
    }

    void RemoveResultFromShelf(string bookId,string title)
    {
        Screens.ConfirmRemoveBook(this,bookId,title,Rebuild);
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
    ListRow? RowAt(NSIndexPath path)=>path.Section<sections.Count && path.Row<sections[path.Section].Rows.Count
        ?sections[path.Section].Rows[path.Row]:null;
    void Run(Page.Option option)=>option.Run();
    public override UITableViewCell GetCell(UITableView table,NSIndexPath path)
    {
        var cell=ListCell.For(table);
        cell.Show(sections[path.Section].Rows[path.Row],table,null,Run);
        return cell;
    }
    public override UIContextMenuConfiguration? GetContextMenuConfiguration(UITableView table,NSIndexPath path,CGPoint point)=>
        RowAt(path) is {} row?Rows.ContextMenu(row,Run):null;
    public override UISwipeActionsConfiguration? GetTrailingSwipeActionsConfiguration(UITableView table,NSIndexPath path)=>
        RowAt(path) is {} row?Rows.Swipe(row,Run):null;
    public override void RowSelected(UITableView table,NSIndexPath path)
    {
        table.DeselectRow(path,true);
        RowAt(path)?.Run?.Invoke();
    }
}
