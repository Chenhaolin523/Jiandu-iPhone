using CoreGraphics;
using Foundation;
using UIKit;
using ReadBox;
using static State;

sealed class ShelfSearchPage : UITableViewController, IUISearchBarDelegate
{
    readonly UISearchBar searchBar;
    readonly Action onShelfChanged;
    Entry[] matches=[];
    string query="";
    bool hasSearched;
    bool autoFocused;

    public ShelfSearchPage(Action shelfChanged) : base(UITableViewStyle.InsetGrouped)
    {
        Title="搜索书架";
        onShelfChanged=shelfChanged;
        searchBar=new UISearchBar(new CGRect(0,0,320,56)) {
            Placeholder="输入书名或作者搜索书架",
            ReturnKeyType=UIReturnKeyType.Search,
            EnablesReturnKeyAutomatically=false,
            SearchBarStyle=UISearchBarStyle.Minimal,
            Delegate=this
        };
        searchBar.AccessibilityLabel="搜索书架";
        searchBar.AccessibilityIdentifier="shelf.searchbar";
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
        matches=Db.Shelf().ToArray();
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
        var all=Db.Shelf();
        matches=string.IsNullOrWhiteSpace(query)
            ? all.ToArray()
            : all.Where(e=>e.Matches(query)).ToArray();
        TableView.ReloadData();
    }

    [Export("searchBarSearchButtonClicked:")]
    public void SearchButtonClicked(UISearchBar bar)
    {
        query=(bar.Text??"").Trim();
        hasSearched=true;
        bar.ResignFirstResponder();
        ReloadMatches();
        UI.SuccessHaptic();
        UI.Say($"搜索完成，共 {matches.Length} 条结果");
    }

    [Export("searchBarCancelButtonClicked:")]
    public void CancelButtonClicked(UISearchBar bar)
    {
        bar.ResignFirstResponder();
        NavigationController?.PopViewController(UI.Animate);
    }

    public override nint NumberOfSections(UITableView table)=>1;
    public override nint RowsInSection(UITableView table,nint section)=>Math.Max(1,matches.Length);
    string HeaderTitle=>
        hasSearched ? $"共 {matches.Length} 本匹配书籍" : $"全部书籍（{matches.Length} 本）";
    public override nfloat GetHeightForHeader(UITableView table,nint section)=>UITableView.AutomaticDimension;
    public override nfloat EstimatedHeightForHeader(UITableView table,nint section)=>44;
    public override UIView GetViewForHeader(UITableView table,nint section)
    {
        var header=table.DequeueReusableHeaderFooterView("header") as SectionHeaderView
            ?? new SectionHeaderView(new NSString("header"));
        header.Configure(HeaderTitle,"shelf.search.header");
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
        var cell=table.DequeueReusableCell("shelfhit") ?? new UITableViewCell(UITableViewCellStyle.Default,"shelfhit");
        if(matches.Length==0) {
            cell.ContentConfiguration=UI.Text("没有找到匹配的书籍");
            cell.SelectionStyle=UITableViewCellSelectionStyle.None;
            cell.IsAccessibilityElement=true;
            cell.AccessibilityLabel="没有找到匹配的书籍";
            cell.AccessibilityValue=null;
            cell.AccessibilityTraits=UIAccessibilityTrait.StaticText;
            cell.AccessibilityCustomActions=null;
            return cell;
        }
        var e=matches[path.Row];
        var desc=string.Join("，",new[]{e.Author,e.Group,e.At.Modified==0 ? $"未读，共 {e.Count} 章":
            $"第 {Math.Min(e.Count,e.At.Chapter+1)} 章，共 {e.Count} 章，第 {e.At.Row+1} 段"}.Where(s=>s!=""));
        var content=UI.Text(e.Title,desc+"，已读 "+Screens.Duration(e.Seconds));
        if(e.Cover is {Length:>0} cover && !UI.Large && table.Bounds.Width>=360) {
            using var data=NSData.FromArray(cover);
            content.Image=UIImage.LoadFromData(data);
            content.ImageProperties.MaximumSize=new CGSize(48,66);
            content.ImageProperties.CornerRadius=6;
        } else if(!UI.Large && table.Bounds.Width>=360) {
            content.Image=UIImage.GetSystemImage("book.closed");
            content.ImageProperties.TintColor=UIColor.SystemBlue;
            content.ImageProperties.MaximumSize=new CGSize(24,24);
        }
        cell.ContentConfiguration=content;
        cell.SelectionStyle=UITableViewCellSelectionStyle.Default;
        cell.IsAccessibilityElement=true;
        cell.AccessibilityLabel=e.Title;
        cell.AccessibilityValue=desc+"，已读 "+Screens.Duration(e.Seconds);
        cell.AccessibilityTraits=UIAccessibilityTrait.Button;
        cell.AccessibilityCustomActions=[
            new UIAccessibilityCustomAction("图书详情",(UIAccessibilityCustomActionHandler)(_=>{OpenEntry(e,"详情");return true;})),
            new UIAccessibilityCustomAction("目录",(UIAccessibilityCustomActionHandler)(_=>{OpenEntry(e,"目录");return true;})),
            new UIAccessibilityCustomAction("书签",(UIAccessibilityCustomActionHandler)(_=>{OpenEntry(e,"书签");return true;})),
            new UIAccessibilityCustomAction("从书架移除",(UIAccessibilityCustomActionHandler)(_=>{
                this.Ask("移除《"+e.Title+"》？","将删除本机正文、进度和书签，原文件不受影响。","移除",()=>{
                    Screens.RemoveBook(e.Id);
                    onShelfChanged();
                    ReloadMatches();
                },true);
                return true;
            }))
        ];
        return cell;
    }

    public override void RowSelected(UITableView table,NSIndexPath path)
    {
        table.DeselectRow(path,true);
        if(matches.Length==0 || path.Row>=matches.Length) return;
        OpenEntry(matches[path.Row],"阅读");
    }
}
