using UIKit;
using Foundation;
using CoreGraphics;
using ReadBox;

partial class Reader
{
    // The table's row counts change only when the corresponding section is reloaded.
    readonly HashSet<int> ready=[],failed=[];
    readonly Dictionary<int,Task> pending=[];
    CancellationTokenSource lifetime=new();
    UISwipeGestureRecognizer? swipeRight;

    public override void LoadView()
    {
        // Assistive technologies read the page right after the call, so only a finger swipe slides.
        var table=new ReadingTable {Turn=direction=>TurnPage(direction),MagicTap=PerformMagicTap};
        TableView=table;
        table.Delegate=this;
        table.DataSource=this;
        var left=new UISwipeGestureRecognizer(()=>{
            if(!UIAccessibility.IsVoiceOverRunning) TurnPage(UIAccessibilityScrollDirection.Left,UI.Animate);
        }) {Direction=UISwipeGestureRecognizerDirection.Left};
        swipeRight=new UISwipeGestureRecognizer(()=>{
            if(!UIAccessibility.IsVoiceOverRunning) TurnPage(UIAccessibilityScrollDirection.Right,UI.Animate);
        }) {Direction=UISwipeGestureRecognizerDirection.Right};
        table.AddGestureRecognizer(left);
        table.AddGestureRecognizer(swipeRight);
    }
    void SelectPosition(int c,int n,bool force=false)
    {
        if(!ready.Contains(c) || n<0 || n>=book.Chapters[c].Paragraphs.Length) return;
        bool changed=c!=chapter;
        if(changed || force) offset=0;
        chapter=c;
        Save(n,force || changed);
        if(!IsPlayingThisBook) AudioPlayer.Shared.SyncPosition(book,chapter,row,offset);
        if(changed || force) { SyncChapterButtons(); Nearby(c); }
    }
    void Nearby(int c)
    {
        if(!active) return;
        Warm(c-1);
        Warm(c+1);
    }
    async void Warm(int c)
    {
        if(!active || c<0 || c>=book.Chapters.Length || ready.Contains(c) || failed.Contains(c) || pending.ContainsKey(c)) return;
        try {await LoadSection(c,lifetime.Token);}
        catch(OperationCanceledException) when(!active || lifetime.IsCancellationRequested) {}
        catch(Exception) {
            if(!active || ready.Contains(c)) return;
            failed.Add(c);
            ReloadPreservingViewport(c);
        }
    }
    async Task LoadSection(int c,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(ready.Contains(c)) return;
        if(!pending.TryGetValue(c,out var work)) {
            work=Fetch(c,lifetime.Token);
            pending[c]=work;
        }
        try {await work.WaitAsync(ct);}
        finally {if(work.IsCompleted && pending.GetValueOrDefault(c)==work) pending.Remove(c);}
    }
    async Task Fetch(int c,CancellationToken token)
    {
        await Task.Yield();
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        var loadingBook=book;
        await Screens.EnsureChapter(loadingBook,c,timeout.Token);
        token.ThrowIfCancellationRequested();
        if(!ReferenceEquals(book,loadingBook)) book.Chapters[c]=loadingBook.Chapters[c];
        failed.Remove(c);
        if(ready.Add(c)) ReloadPreservingViewport(c);
    }
    // Keep the currently visible chapter anchored when an earlier chapter expands from its 1-row stub.
    void ReloadPreservingViewport(int section)
    {
        var visible=TableView.IndexPathsForVisibleRows?.OrderBy(p=>p.Section).ThenBy(p=>p.Row).ToArray();
        var anchor=visible?.FirstOrDefault(p=>p.Section==chapter)??visible?.FirstOrDefault();
        bool above=anchor!=null && section<anchor.Section;
        double topY=TableView.ContentOffset.Y+TableView.AdjustedContentInset.Top;
        double offsetFromTop=above?TableView.RectForRowAtIndexPath(anchor!).Y-topY:0;
        bool wasReflowing=reflowing,cutShort=above && turning;
        reflowing=true;
        try {
            UIView.PerformWithoutAnimation(()=>{
                TableView.ReloadSections(NSIndexSet.FromIndex(section),UITableViewRowAnimation.None);
                TableView.LayoutIfNeeded();
                if(!above || anchor==null) return;
                // ScrollToRow forces UIKit to jump directly to the target section regardless of estimated heights above it.
                TableView.ScrollToRow(anchor,UITableViewScrollPosition.Top,false);
                TableView.LayoutIfNeeded();
                if(anchor.Row==0 && offsetFromTop>1) {
                    ScrollTo(TableView.RectForHeaderInSection(anchor.Section).Y);
                } else if(Math.Abs(offsetFromTop)>1) {
                    double exactRowY=TableView.RectForRowAtIndexPath(anchor).Y;
                    ScrollTo(exactRowY-offsetFromTop);
                }
            });
        } finally {reflowing=wasReflowing;}
        if(!cutShort) return;
        turning=false;
        FinishTurn();
    }
    public override void WillDisplay(UITableView table,UITableViewCell cell,NSIndexPath path)
    {
        if(!active || reflowing) return;
        int c=path.Section;
        if(!ready.Contains(c)) Warm(c);
        else {
            if(path.Row<=2) Warm(c-1);
            if(path.Row>=book.Chapters[c].Paragraphs.Length-3) Warm(c+1);
        }
    }
    public override nint NumberOfSections(UITableView table)=>book.Chapters.Length;
    public override nint RowsInSection(UITableView table,nint section)=>
        ready.Contains((int)section)?book.Chapters[section].Paragraphs.Length:1;
    void Reveal(bool focus,bool alignTop=false,bool focusParagraph=false)
    {
        if(chapter<0 || chapter>=book.Chapters.Length || !ready.Contains(chapter)) return;
        var lines=book.Chapters[chapter].Paragraphs;
        if(lines.Length==0) return;
        turning=false;
        row=Math.Clamp(row,0,lines.Length-1);
        var path=NSIndexPath.FromRowSection(row,chapter);
        bool smooth=!focus && !alignTop && IsPlayingThisBook && UI.Animate && !UIAccessibility.IsVoiceOverRunning;
        // Centering a paragraph taller than the page would hide its beginning.
        double page=TableView.Bounds.Height-TableView.AdjustedContentInset.Top-TableView.AdjustedContentInset.Bottom;
        bool top=focus || alignTop || TableView.RectForRowAtIndexPath(path).Height>page*.8;
        TableView.ScrollToRow(path,top?UITableViewScrollPosition.Top:UITableViewScrollPosition.Middle,smooth);
        if(!focusParagraph && row==0 && (focus || alignTop)) {
            TableView.LayoutIfNeeded();
            ScrollTo(TableView.RectForHeaderInSection(chapter).Y);
        }
        if(!focus) return;
        if(!UIAccessibility.IsVoiceOverRunning) return;
        TableView.LayoutIfNeeded();
        UIView? target=!focusParagraph && row==0?TableView.GetHeaderView(chapter):null;
        target??=TableView.CellAt(path);
        if(target!=null) UIAccessibility.PostNotification(UIAccessibilityPostNotification.LayoutChanged,target);
    }
    void ScrollTo(double y,bool animated=false)
    {
        var inset=TableView.AdjustedContentInset;
        double height=TableView.Bounds.Height-inset.Top-inset.Bottom;
        double top=Math.Clamp(y,0,Math.Max(0,TableView.ContentSize.Height-height));
        TableView.SetContentOffset(new CGPoint(0,top-inset.Top),animated);
        if(!animated) TableView.LayoutIfNeeded();
    }
    bool TurnPage(UIAccessibilityScrollDirection direction,bool smooth=false)
    {
        if(!active || loading!=null) return false;
        bool forward=direction==UIAccessibilityScrollDirection.Left;
        CancelPendingFocus();
        TableView.LayoutIfNeeded();
        var inset=TableView.AdjustedContentInset;
        double top=TableView.ContentOffset.Y+inset.Top;
        double height=TableView.Bounds.Height-inset.Top-inset.Bottom;
        if(height<44) return false;
        double delta=Math.Max(height*.55,height-UI.BodyFont.LineHeight*2);
        // A second swipe during the slide continues from the page being turned to.
        if(turning && Math.Abs(turnTarget-top)<height) top=turnTarget;
        double targetTop=Math.Clamp(top+(forward?delta:-delta),0,Math.Max(0,TableView.ContentSize.Height-height));
        if(Math.Abs(targetTop-top)<1) {
            UI.Report(forward?"已到书末":"已到书首");
            return false;
        }
        if(!smooth) {
            turning=false;
            // Self-sizing rows change the table's absolute offsets as UIKit lays out chapters.
            // A synchronous accessibility turn must point to a real paragraph before returning.
            var paths=TableView.IndexPathsForVisibleRows??[];
            var frames=paths.Select(p=>{
                var rect=TableView.RectForRowAtIndexPath(p);
                return (Top:rect.Y-top,Bottom:rect.Y+rect.Height-top);
            }).ToArray();
            int anchor=ReadingNavigation.PageAnchor(frames,height,Math.Abs(targetTop-top),forward);
            if(anchor>=0) {
                TableView.ScrollToRow(paths[anchor],forward?UITableViewScrollPosition.Top:UITableViewScrollPosition.Bottom,false);
                TableView.LayoutIfNeeded();
            } else ScrollTo(targetTop);
            FinishTurn();
            return true;
        }
        // While the page slides, the table still reports the old rows.
        ScrollTo(targetTop,animated:true);
        turning=true;
        turnTarget=targetTop;
        return true;
    }
    bool turning;
    double turnTarget;
    [Export("scrollViewDidEndScrollingAnimation:")]
    public void TurnEnded(UIScrollView view)
    {
        if(!turning) return;
        turning=false;
        if(active) FinishTurn();
    }
    void FinishTurn()
    {
        double y=TableView.ContentOffset.Y+TableView.AdjustedContentInset.Top;
        var visible=TableView.IndexPathsForVisibleRows?.OrderBy(p=>p.Section).ThenBy(p=>p.Row).ToArray();
        if(visible is not {Length:>0}) return;
        var path=visible.FirstOrDefault(p=>TableView.RectForRowAtIndexPath(p).Y>=y-1)??visible[0];
        if(!ready.Contains(path.Section)) {
            Warm(path.Section);
            UIAccessibility.PostNotification(UIAccessibilityPostNotification.PageScrolled,
                new NSString($"{book.Chapters[path.Section].Title}，正在加载"));
            return;
        }
        if(!IsPlayingThisBook) {
            SelectPosition(path.Section,path.Row);
            State.Persist(db=>db.RecordHistory(book,chapter,row,openedAt));
        }
        UIAccessibility.PostNotification(UIAccessibilityPostNotification.PageScrolled,
            new NSString($"{book.Chapters[path.Section].Title}，第 {path.Row+1} 段"));
    }
}
