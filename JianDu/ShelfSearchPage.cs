using CoreGraphics;
using Foundation;
using UIKit;
using ReadBox;
using static State;

sealed class ShelfSearchPage : UITableViewController, IUISearchBarDelegate
{
    const string HistoryScope="shelf";
    readonly UISearchBar searchBar;
    readonly Action onShelfChanged;
    Entry[] matches=[];
    string[] history=[];
    string query="";
    bool autoFocused,opening;
    NSTimer? countAnnounce;

    bool ShowHistory => query=="" && history.Length>0;

    public ShelfSearchPage(Action shelfChanged) : base(UITableViewStyle.InsetGrouped)
    {
        Title="搜索书架";
        onShelfChanged=shelfChanged;
        searchBar=new UISearchBar(new CGRect(0,0,320,44)) {
            Placeholder="按书名或作者搜索",
            ReturnKeyType=UIReturnKeyType.Search,
            EnablesReturnKeyAutomatically=false,
            SearchBarStyle=UISearchBarStyle.Minimal,
            Delegate=this
        };
        searchBar.IsAccessibilityElement=false;
        searchBar.AccessibilityIdentifier="shelf.searchbar";
        searchBar.SearchTextField.AccessibilityLabel="搜索书架";
        searchBar.SearchTextField.ClearButtonMode=UITextFieldViewMode.WhileEditing;
        UI.ConfigureSearch(NavigationItem,searchBar,()=>CancelButtonClicked(searchBar));
    }

    public override bool AccessibilityPerformEscape()
    {
        searchBar.ResignFirstResponder();
        NavigationController?.PopViewController(UI.Animate);
        return true;
    }

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        TableView.KeyboardDismissMode=UIScrollViewKeyboardDismissMode.OnDrag;
        UI.MakePlain(TableView);
        UI.Layout(TableView);
        ReloadMatches();
    }

    public override void ViewWillAppear(bool animated)
    {
        base.ViewWillAppear(animated);
        NavigationController?.SetToolbarHidden(true,false);
        UI.Layout(TableView);
        ReloadMatches();
    }

    public override void ViewDidAppear(bool animated)
    {
        base.ViewDidAppear(animated);
        if(!autoFocused) {
            autoFocused=true;
            searchBar.BecomeFirstResponder();
        }
    }
    public override void ViewWillDisappear(bool animated)
    {
        CancelCount();
        base.ViewWillDisappear(animated);
    }

    void ReloadMatches()
    {
        history=Db.SearchHistory(HistoryScope).ToArray();
        var all=Db.Shelf();
        matches=query=="" ? all.ToArray() : all.Where(e=>e.Matches(query)).ToArray();
        TableView.ReloadData();
    }
    void Filter(string text)
    {
        string term=text.Trim();
        if(term==query) return;
        query=term;
        ReloadMatches();
        UI.ScrollToStart(TableView);
    }
    void CancelCount()
    {
        countAnnounce?.Invalidate();countAnnounce?.Dispose();countAnnounce=null;
    }

    void RunSearch(string term)
    {
        CancelCount();
        searchBar.Text=term.Trim();
        Filter(term);
        Remember();
        searchBar.ResignFirstResponder();
        UI.Haptic();
        UI.Say($"共 {matches.Length} 条结果");
    }
    void Remember()
    {
        if(query.Length>0) Db.AddSearchHistory(HistoryScope,query);
    }

    void DeleteHistoryTerm(string term)=>UI.DeleteHistoryTerm(this,HistoryScope,term,ReloadMatches);

    void ConfirmClearHistory()
    {
        this.Ask("确认清空所有搜索历史吗？","清空后将删除书架搜索的全部历史记录。","清空",()=>{
            Db.ClearSearchHistory(HistoryScope);
            UI.SuccessHaptic();
            ReloadMatches();
            UI.ScrollToStart(TableView);
            UI.Say("已清空搜索历史");
        },destructive:true);
    }

    // The shelf is local, so results follow the typing. Pinyin that is still being composed is not a query yet.
    [Export("searchBar:textDidChange:")]
    public void TextChanged(UISearchBar bar,string searchText)
    {
        CancelCount();
        if(bar.SearchTextField.MarkedTextRange!=null) return;
        Filter(searchText);
        // Wait for a pause, otherwise the count interrupts the echo of each typed character.
        if(query!="" && UIAccessibility.IsVoiceOverRunning) countAnnounce=NSTimer.CreateScheduledTimer(TimeSpan.FromSeconds(1),_=>{
            countAnnounce=null;
            UI.Say($"共 {matches.Length} 条结果",queue:true);
        });
    }

    [Export("searchBarSearchButtonClicked:")]
    public void SearchButtonClicked(UISearchBar bar)=>RunSearch(bar.Text??"");

    [Export("searchBarCancelButtonClicked:")]
    public void CancelButtonClicked(UISearchBar bar)
    {
        bar.ResignFirstResponder();
        NavigationController?.PopViewController(UI.Animate);
    }

    public override nint NumberOfSections(UITableView table)=>ShowHistory?2:1;
    public override nint RowsInSection(UITableView table,nint section)=>
        (ShowHistory && section==0) ? history.Length : Math.Max(1,matches.Length);
    string BooksHeaderTitle=>query!="" ? $"共 {matches.Length} 本匹配书籍" : $"全部书籍（{matches.Length} 本）";
    public override nfloat GetHeightForHeader(UITableView table,nint section)=>UITableView.AutomaticDimension;
    public override nfloat EstimatedHeightForHeader(UITableView table,nint section)=>44;
    public override UIView GetViewForHeader(UITableView table,nint section)
    {
        if(ShowHistory && section==0) {
            var histHeader=table.DequeueReusableHeaderFooterView("historyHeader") as SearchHistoryHeaderView
                ?? new SearchHistoryHeaderView(new NSString("historyHeader"));
            histHeader.Configure((int)section,ConfirmClearHistory);
            return histHeader;
        }
        var header=table.DequeueReusableHeaderFooterView("header") as SectionHeaderView
            ?? new SectionHeaderView(new NSString("header"));
        header.Configure(BooksHeaderTitle,"shelf.search.header",(int)section);
        return header;
    }

    async void OpenEntry(Entry e,string target)
    {
        if(opening) return;
        opening=true;
        Remember();
        using var cts=new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var notice=new BusyNotice(this,"正在打开图书");
        try {
            var screen=await Screens.BookScreen(e,target,cts.Token);
            if(NavigationController?.TopViewController==this) this.Push(screen);
        } catch(OperationCanceledException) { UI.Report("操作超时，请重试"); }
        catch(Exception ex) { this.Notice("无法打开图书",ex.Message); }
        finally { opening=false; }
    }
    ListRow? RowFor(NSIndexPath path)
    {
        if(ShowHistory && path.Section==0) {
            if(path.Row>=history.Length) return null;
            string term=history[path.Row];
            return new(term,null,()=>RunSearch(term)) {
                Symbol="clock.arrow.circlepath",QuietSymbol=true,Disclosure=false,
                Options=[new("删除",()=>DeleteHistoryTerm(term),true,"trash")]
            };
        }
        if(matches.Length==0) return new(query==""?"书架还是空的":"没有找到匹配的书籍");
        if(path.Row>=matches.Length) return null;
        var e=matches[path.Row];
        return Screens.BookRow(e,()=>OpenEntry(e,"阅读"),Screens.BookOptions(this,e,target=>OpenEntry(e,target),()=>{
            onShelfChanged();
            ReloadMatches();
        }));
    }
    void Run(Page.Option option)=>option.Run();
    public override UITableViewCell GetCell(UITableView table,NSIndexPath path)
    {
        var cell=ListCell.For(table);
        cell.Show(RowFor(path)??new(""),table,null,Run);
        return cell;
    }
    public override UIContextMenuConfiguration? GetContextMenuConfiguration(UITableView table,NSIndexPath path,CGPoint point)=>
        RowFor(path) is {} row?Rows.ContextMenu(row,Run):null;
    public override UISwipeActionsConfiguration? GetTrailingSwipeActionsConfiguration(UITableView table,NSIndexPath path)=>
        RowFor(path) is {} row?Rows.Swipe(row,Run):null;
    public override void RowSelected(UITableView table,NSIndexPath path)
    {
        table.DeselectRow(path,true);
        RowFor(path)?.Run?.Invoke();
    }
}
