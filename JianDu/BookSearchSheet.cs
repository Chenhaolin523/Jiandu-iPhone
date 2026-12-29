using CoreGraphics;
using Foundation;
using UIKit;
using ReadBox;

sealed class BookSearchSheet : UITableViewController, IUISearchBarDelegate
{
    readonly Book book;
    readonly Action<int,int,int> onSelect;
    readonly UISearchBar searchBar;
    BookMatch[] matches=[];
    int searchedChapters,totalChapters;
    string query="";
    bool searching,hasSearched,autoFocused;
    CancellationTokenSource? activeTask;
    UITapGestureRecognizer? outsideTap;
    string? failure;

    public static UINavigationController Create(Book book,Action<int,int,int> onSelect)
    {
        var controller=new BookSearchSheet(book,onSelect);
        var nav=new UINavigationController(controller) {
            ModalPresentationStyle=UIModalPresentationStyle.PageSheet,
            ModalInPresentation=false
        };
        if(nav.SheetPresentationController is {} sheet) {
            sheet.Detents=UI.Large
                ? [UISheetPresentationControllerDetent.CreateLargeDetent()]
                : [UISheetPresentationControllerDetent.CreateMediumDetent(),UISheetPresentationControllerDetent.CreateLargeDetent()];
            sheet.PrefersGrabberVisible=true;
            sheet.PreferredCornerRadius=20;
        }
        return nav;
    }

    BookSearchSheet(Book book,Action<int,int,int> onSelect) : base(UITableViewStyle.InsetGrouped)
    {
        this.book=book;
        this.onSelect=onSelect;
        totalChapters=book.Chapters.Length;
        Title="全文搜索";
        string guide=book.Source==""
            ? "支持完整词组、空格多词及模糊匹配"
            : "搜索已下载的章节，支持多词及模糊匹配";
        searchBar=new UISearchBar(new CGRect(0,0,320,44)) {
            Placeholder=guide,
            ReturnKeyType=UIReturnKeyType.Search,
            EnablesReturnKeyAutomatically=true,
            SearchBarStyle=UISearchBarStyle.Minimal,
            Delegate=this
        };
        searchBar.AccessibilityLabel="搜索全文";
        searchBar.AccessibilityIdentifier="booksearch.bar";
        searchBar.SearchTextField.AccessibilityLabel="搜索全文";
        searchBar.SearchTextField.ClearButtonMode=UITextFieldViewMode.WhileEditing;
        NavigationItem.LargeTitleDisplayMode=UINavigationItemLargeTitleDisplayMode.Never;
        NavigationItem.TitleView=searchBar;
        NavigationItem.RightBarButtonItem=new UIBarButtonItem("关闭",UIBarButtonItemStyle.Done,(_,_)=>Dismiss()) {
            AccessibilityIdentifier="booksearch.close"
        };
    }

    void CancelSearch()
    {
        var request=activeTask;
        activeTask=null;
        request?.Cancel();
    }
    void Dismiss()
    {
        CancelSearch();
        searchBar.ResignFirstResponder();
        DismissViewController(UI.Animate,null);
    }

    public override bool AccessibilityPerformEscape()
    {
        Dismiss();
        return true;
    }

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        TableView.KeyboardDismissMode=UIScrollViewKeyboardDismissMode.OnDrag;
        UI.Layout(TableView);
        TableView.AccessibilityCustomRotors=[
            UI.HeadingRotor(TableView,()=>1,s=>s==0 && !string.IsNullOrEmpty(HeaderText))
        ];
    }

    public override void ViewDidAppear(bool animated)
    {
        base.ViewDidAppear(animated);
        if(outsideTap==null && NavigationController?.PresentationController?.ContainerView is {} container) {
            outsideTap=new UITapGestureRecognizer(Dismiss) {
                CancelsTouchesInView=false,
                ShouldReceiveTouch=(_,touch)=>NavigationController?.View is {} panel &&
                    !panel.Bounds.Contains(touch.LocationInView(panel))
            };
            container.AddGestureRecognizer(outsideTap);
        }
        if(!autoFocused) {
            autoFocused=true;
            searchBar.BecomeFirstResponder();
        }
    }

    public override void ViewDidDisappear(bool animated)
    {
        CancelSearch();
        if(outsideTap!=null) {
            outsideTap.View?.RemoveGestureRecognizer(outsideTap);
            outsideTap.Dispose();
            outsideTap=null;
        }
        base.ViewDidDisappear(animated);
    }

    [Export("searchBar:textDidChange:")]
    public void TextChanged(UISearchBar bar,string searchText)
    {
        if(!searching && string.IsNullOrWhiteSpace(searchText) && (hasSearched || failure!=null)) {
            hasSearched=false;
            failure=null;
            query="";
            matches=[];
            TableView.ReloadData();
        }
    }

    [Export("searchBarSearchButtonClicked:")]
    public void SearchButtonClicked(UISearchBar bar)
    {
        string term=(bar.Text??"").Trim();
        if(term.Length==0) return;
        bar.ResignFirstResponder();
        RunSearch(term);
    }

    async void RunSearch(string term)
    {
        CancelSearch();
        using var cts=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        activeTask=cts;
        var ct=cts.Token;

        failure=null;
        query=term;
        hasSearched=true;
        searching=true;
        matches=[];
        TableView.ReloadData();
        UI.Say($"正在搜索{term}");

        try {
            string dbPath=State.DatabasePath;
            var report=await Task.Run(()=>{
                using var db=new Library(dbPath);
                return ReadingNavigation.SearchBook(book,term,
                    c=>db.ReadChapter(book.Id,c,book.Chapters[c].Url),
                    ct:ct);
            },ct);
            ct.ThrowIfCancellationRequested();
            if(activeTask!=cts) return;
            matches=report.Matches;
            searchedChapters=report.SearchedChapters;
            totalChapters=report.TotalChapters;
            searching=false;
            TableView.ReloadData();
            UI.SuccessHaptic();
            string note=searchedChapters<totalChapters?$"（已搜索 {searchedChapters}/{totalChapters} 个已缓存章节）":"";
            if(matches.Length>0) UI.Focus(TableView,0,0);
            else UI.Say($"未找到匹配内容{note}");
        } catch(Exception ex) {
            if(activeTask!=cts || ViewIfLoaded?.Window==null) return;
            failure=ex is OperationCanceledException ? "搜索超时，请缩短关键词后重试" : "搜索失败，"+ex.Message;
            searching=false;
            TableView.ReloadData();
            UI.Say(failure);
        } finally {
            if(activeTask==cts) activeTask=null;
        }
    }

    static NSAttributedString Highlight(string sentence,string term)
    {
        var attr=new NSMutableAttributedString(sentence,new UIStringAttributes {
            Font=UI.BodyFont,
            ForegroundColor=UIColor.Label
        });
        var boldDesc=UI.BodyFont.FontDescriptor.CreateWithTraits(UIFontDescriptorSymbolicTraits.Bold);
        var boldFont=boldDesc!=null ? UIFont.FromDescriptor(boldDesc,0) ?? UI.BodyFont : UI.BodyFont;
        var tokens=term.Split([' ','\t','\u3000'],StringSplitOptions.RemoveEmptyEntries);
        foreach(var tok in tokens.Length>0?tokens:[term]) {
            if(tok.Length==0) continue;
            int idx=sentence.IndexOf(tok,StringComparison.OrdinalIgnoreCase);
            if(idx>=0) {
                attr.AddAttributes(new UIStringAttributes {
                    Font=boldFont,
                    ForegroundColor=UIColor.Label
                },new NSRange(idx,tok.Length));
            }
        }
        return attr;
    }

    public override nint NumberOfSections(UITableView table)=>1;
    public override nint RowsInSection(UITableView table,nint section)
    {
        if(failure!=null || searching) return 1;
        if(!hasSearched) return 0;
        return Math.Max(1,matches.Length);
    }
    string? HeaderText {
        get {
            if(!hasSearched || failure!=null) return null;
            if(searching) return $"正在搜索「{query}」";
            string scope=searchedChapters<totalChapters?$"（已缓存 {searchedChapters}/{totalChapters} 章）":"";
            return $"共找到 {matches.Length} 处匹配{scope}";
        }
    }
    public override nfloat GetHeightForHeader(UITableView table,nint section)=>
        string.IsNullOrEmpty(HeaderText)?0.01f:UITableView.AutomaticDimension;
    public override nfloat EstimatedHeightForHeader(UITableView table,nint section)=>
        string.IsNullOrEmpty(HeaderText)?0.01f:44;
    public override UIView GetViewForHeader(UITableView table,nint section)
    {
        if(HeaderText is not {Length:>0} title) return null!;
        var header=table.DequeueReusableHeaderFooterView("header") as SectionHeaderView
            ?? new SectionHeaderView(new NSString("header"));
        header.Configure(title,"booksearch.header",(int)section);
        return header;
    }

    public override UITableViewCell GetCell(UITableView table,NSIndexPath path)
    {
        var cell=table.DequeueReusableCell("bookmatch") ?? new UITableViewCell(UITableViewCellStyle.Default,"bookmatch");
        cell.Accessory=UITableViewCellAccessory.None;
        cell.AccessibilityHint=null;
        if(failure!=null) {
            cell.ContentConfiguration=UI.Text(failure);
            cell.AccessoryView=null;
            cell.SelectionStyle=UITableViewCellSelectionStyle.None;
            cell.IsAccessibilityElement=true;
            cell.AccessibilityLabel=failure;
            cell.AccessibilityValue=null;
            cell.AccessibilityTraits=UIAccessibilityTrait.StaticText;
            return cell;
        }
        if(searching) {
            cell.ContentConfiguration=UI.Text("正在搜索全文","请稍候");
            var spinner=new UIActivityIndicatorView(UIActivityIndicatorViewStyle.Medium) {IsAccessibilityElement=false};
            spinner.StartAnimating();
            cell.AccessoryView=spinner;
            cell.SelectionStyle=UITableViewCellSelectionStyle.None;
            cell.IsAccessibilityElement=true;
            cell.AccessibilityLabel="正在搜索全文";
            cell.AccessibilityValue="请稍候";
            cell.AccessibilityTraits=UIAccessibilityTrait.StaticText;
            return cell;
        }
        if(matches.Length==0) {
            string tip=searchedChapters<totalChapters?"仅搜索了已缓存章节，可打开对应章节后再试":"可尝试更短的关键词";
            cell.ContentConfiguration=UI.Text("未找到匹配内容",tip);
            cell.AccessoryView=null;
            cell.SelectionStyle=UITableViewCellSelectionStyle.None;
            cell.IsAccessibilityElement=true;
            cell.AccessibilityLabel="未找到匹配内容";
            cell.AccessibilityValue=tip;
            cell.AccessibilityTraits=UIAccessibilityTrait.StaticText;
            return cell;
        }
        var hit=matches[path.Row];
        var content=UI.Text(hit.Sentence,hit.ChapterTitle);
        content.AttributedText=Highlight(hit.Sentence,query);
        cell.ContentConfiguration=content;
        cell.AccessoryView=null;
        cell.Accessory=UITableViewCellAccessory.DisclosureIndicator;
        cell.SelectionStyle=UITableViewCellSelectionStyle.Default;
        cell.IsAccessibilityElement=true;
        // Read the matching sentence first, then its chapter title.
        cell.AccessibilityLabel=hit.Sentence;
        cell.AccessibilityValue=hit.ChapterTitle;
        cell.AccessibilityHint="轻点跳转到该位置";
        cell.AccessibilityTraits=UIAccessibilityTrait.Button;
        return cell;
    }

    public override void RowSelected(UITableView table,NSIndexPath path)
    {
        table.DeselectRow(path,true);
        if(searching || !hasSearched || path.Row>=matches.Length) return;
        var hit=matches[path.Row];
        CancelSearch();
        searchBar.ResignFirstResponder();
        DismissViewController(UI.Animate,()=>onSelect(hit.Chapter,hit.Row,hit.Offset));
    }
}
