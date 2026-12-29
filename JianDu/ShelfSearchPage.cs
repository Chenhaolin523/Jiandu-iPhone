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
    bool hasSearched;
    bool autoFocused;

    bool ShowHistory => !hasSearched && history.Length>0;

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
        UI.Layout(TableView);
        UI.InstallHeadingRotor(this,static (page,s)=>true);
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

    void ReloadMatches()
    {
        history=Db.SearchHistory(HistoryScope).ToArray();
        var all=Db.Shelf();
        matches=string.IsNullOrWhiteSpace(query)
            ? all.ToArray()
            : all.Where(e=>e.Matches(query)).ToArray();
        TableView.ReloadData();
    }

    void RunSearch(string term)
    {
        query=term.Trim();
        if(query.Length>0) Db.AddSearchHistory(HistoryScope,query);
        hasSearched=true;
        searchBar.Text=query;
        searchBar.ResignFirstResponder();
        ReloadMatches();
        UI.ScrollToStart(TableView);
        UI.SuccessHaptic();
        UI.Say($"搜索完成，共 {matches.Length} 条结果");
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

    [Export("searchBar:textDidChange:")]
    public void TextChanged(UISearchBar bar,string searchText)
    {
        if(string.IsNullOrWhiteSpace(searchText) && hasSearched) {
            hasSearched=false;
            query="";
            ReloadMatches();
            UI.ScrollToStart(TableView);
        }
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
    string BooksHeaderTitle=>
        hasSearched ? $"共 {matches.Length} 本匹配书籍" : $"全部书籍（{matches.Length} 本）";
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
        using var cts=new CancellationTokenSource(TimeSpan.FromSeconds(45));
        NavigationItem.Prompt="正在打开图书";
        try {
            var b=await Task.Run(()=>{using var db=new Library(State.DatabasePath); return db.Open(e.Id,false);},cts.Token);
            int c=Math.Clamp(e.At.Chapter,0,b.Chapters.Length-1);
            if(target=="阅读") await Screens.EnsureChapter(b,c,cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            if(NavigationController?.TopViewController!=this) return;
            void Choose(Page q,int section,int r)=>Screens.Read(q,b,section,r);
            this.Push(target switch {
                "目录"=>Screens.Contents(b,Choose,c),
                "书签"=>Screens.Marks(b,Choose),
                "详情"=>Screens.Detail(b),
                _=>new Reader(b,c,e.At.Row)
            });
        } catch(OperationCanceledException) {}
        catch(Exception ex) { this.Notice("无法打开图书",ex.Message); }
        finally { NavigationItem.Prompt=null; }
    }

    public override UITableViewCell GetCell(UITableView table,NSIndexPath path)
    {
        if(ShowHistory && path.Section==0) {
            var histCell=table.DequeueReusableCell("shelfhist") ?? new UITableViewCell(UITableViewCellStyle.Default,"shelfhist");
            string term=history[path.Row];
            var hc=UI.Text(term);
            if(!UI.Large && table.Bounds.Width>=360) {
                hc.Image=UIImage.GetSystemImage("clock.arrow.circlepath");
                hc.ImageProperties.TintColor=UIColor.SecondaryLabel;
                hc.ImageProperties.MaximumSize=new CGSize(22,22);
            }
            histCell.ContentConfiguration=hc;
            histCell.Accessory=UITableViewCellAccessory.None;
            histCell.SelectionStyle=UITableViewCellSelectionStyle.Default;
            histCell.IsAccessibilityElement=true;
            histCell.AccessibilityLabel=term;
            histCell.AccessibilityValue=null;
            histCell.AccessibilityHint=null;
            histCell.AccessibilityTraits=UIAccessibilityTrait.Button;
            histCell.AccessibilityCustomActions=[
                new UIAccessibilityCustomAction("删除",(UIAccessibilityCustomActionHandler)(_=>{
                    DeleteHistoryTerm(term);
                    return true;
                }))
            ];
            return histCell;
        }

        var cell=table.DequeueReusableCell("shelfhit") ?? new UITableViewCell(UITableViewCellStyle.Default,"shelfhit");
        if(matches.Length==0) {
            cell.ContentConfiguration=UI.Text("没有找到匹配的书籍");
            cell.Accessory=UITableViewCellAccessory.None;
            cell.SelectionStyle=UITableViewCellSelectionStyle.None;
            cell.IsAccessibilityElement=true;
            cell.AccessibilityLabel="没有找到匹配的书籍";
            cell.AccessibilityValue=null;
            cell.AccessibilityTraits=UIAccessibilityTrait.StaticText;
            cell.AccessibilityCustomActions=null;
            return cell;
        }
        var e=matches[path.Row];
        var desc=string.Join(" · ",new[]{e.Author,e.Group,e.At.Modified==0 ? $"未读 · 共 {e.Count} 章":
            $"第 {Math.Min(e.Count,e.At.Chapter+1)} / {e.Count} 章"}.Where(s=>s!=""));
        var content=UI.Text(e.Title,desc+" · 已读 "+Screens.Duration(e.Seconds));
        if(!UI.Large && table.Bounds.Width>=360) {
            content.Image=BookArt.Cover(e.Id,e.Title,e.Cover,44f,60f);
            content.ImageProperties.MaximumSize=new CGSize(44,60);
            content.ImageProperties.CornerRadius=6;
        }
        cell.ContentConfiguration=content;
        cell.Accessory=UITableViewCellAccessory.DisclosureIndicator;
        cell.SelectionStyle=UITableViewCellSelectionStyle.Default;
        cell.IsAccessibilityElement=true;
        cell.AccessibilityLabel=e.Title;
        cell.AccessibilityValue=desc+" · 已读 "+Screens.Duration(e.Seconds);
        cell.AccessibilityTraits=UIAccessibilityTrait.Button;
        cell.AccessibilityCustomActions=[
            new UIAccessibilityCustomAction("图书详情",(UIAccessibilityCustomActionHandler)(_=>{OpenEntry(e,"详情");return true;})),
            new UIAccessibilityCustomAction("目录",(UIAccessibilityCustomActionHandler)(_=>{OpenEntry(e,"目录");return true;})),
            new UIAccessibilityCustomAction("书签",(UIAccessibilityCustomActionHandler)(_=>{OpenEntry(e,"书签");return true;})),
            new UIAccessibilityCustomAction("从书架移除",(UIAccessibilityCustomActionHandler)(_=>{RemoveEntry(e);return true;}))
        ];
        return cell;
    }

    void RemoveEntry(Entry e)=>Screens.ConfirmRemoveBook(this,e.Id,e.Title,()=>{
        onShelfChanged();
        ReloadMatches();
    });

    public override UIContextMenuConfiguration? GetContextMenuConfiguration(UITableView table,NSIndexPath path,CGPoint point)
    {
        if(ShowHistory && path.Section==0 && path.Row<history.Length) {
            string term=history[path.Row];
            return UIContextMenuConfiguration.Create(null,null,_=>{
                var del=UIAction.Create("删除",UIImage.GetSystemImage("trash"),null,_=>BeginInvokeOnMainThread(()=>DeleteHistoryTerm(term)));
                del.Attributes=UIMenuElementAttributes.Destructive;
                return UIMenu.Create([del]);
            });
        }
        if(path.Section!=(ShowHistory?1:0) || path.Row>=matches.Length) return null;
        var entry=matches[path.Row];
        return UIContextMenuConfiguration.Create(null,null,_=>{
            var remove=UIAction.Create("从书架移除",UIImage.GetSystemImage("trash"),null,
                _=>BeginInvokeOnMainThread(()=>RemoveEntry(entry)));
            remove.Attributes=UIMenuElementAttributes.Destructive;
            return UIMenu.Create([
                UIAction.Create("图书详情",UIImage.GetSystemImage("info.circle"),null,_=>BeginInvokeOnMainThread(()=>OpenEntry(entry,"详情"))),
                UIAction.Create("目录",UIImage.GetSystemImage("list.bullet"),null,_=>BeginInvokeOnMainThread(()=>OpenEntry(entry,"目录"))),
                UIAction.Create("书签",UIImage.GetSystemImage("bookmark"),null,_=>BeginInvokeOnMainThread(()=>OpenEntry(entry,"书签"))),
                remove
            ]);
        });
    }

    public override void RowSelected(UITableView table,NSIndexPath path)
    {
        table.DeselectRow(path,true);
        if(ShowHistory && path.Section==0) {
            if(path.Row<history.Length) RunSearch(history[path.Row]);
            return;
        }
        if(matches.Length==0 || path.Row>=matches.Length) return;
        OpenEntry(matches[path.Row],"阅读");
    }
}
