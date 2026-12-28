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

    public override void LoadView()
    {
        var table=new ReadingTable {Turn=TurnPage};
        TableView=table;
        table.Delegate=this;
        table.DataSource=this;
        foreach(var direction in new[]{UISwipeGestureRecognizerDirection.Left,UISwipeGestureRecognizerDirection.Right}) {
            table.AddGestureRecognizer(new UISwipeGestureRecognizer(()=>{
                if(!UIAccessibility.IsVoiceOverRunning) TurnPage(direction==UISwipeGestureRecognizerDirection.Left?
                    UIAccessibilityScrollDirection.Left:UIAccessibilityScrollDirection.Right);
            }) {Direction=direction});
        }
    }
    void SelectPosition(int c,int n,bool force=false)
    {
        if(!ready.Contains(c) || n<0 || n>=book.Chapters[c].Paragraphs.Length) return;
        bool changed=c!=chapter;
        if(changed || force) offset=0;
        chapter=c;
        Save(n,force || changed);
        if(changed || force) Nearby(c);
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
            TableView.ReloadSections(NSIndexSet.FromIndex(c),UITableViewRowAnimation.None);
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
        await Screens.EnsureChapter(book,c,timeout.Token);
        token.ThrowIfCancellationRequested();
        failed.Remove(c);
        if(ready.Add(c)) TableView.ReloadSections(NSIndexSet.FromIndex(c),UITableViewRowAnimation.None);
    }
    public override void WillDisplay(UITableView table,UITableViewCell cell,NSIndexPath path)
    {
        if(!active) return;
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
    void Reveal(bool focus)
    {
        var path=NSIndexPath.FromRowSection(row,chapter);
        TableView.ScrollToRow(path,focus?UITableViewScrollPosition.Top:UITableViewScrollPosition.Middle,false);
        if(!focus) return;
        TableView.LayoutIfNeeded();
        if(row==0) {
            var top=TableView.RectForHeaderInSection(chapter).Y;
            ScrollTo(top);
        }
        if(!UIAccessibility.IsVoiceOverRunning) return;
        UIView? target=row==0?TableView.GetHeaderView(chapter):null;
        target??=TableView.CellAt(path);
        if(target!=null) UIAccessibility.PostNotification(UIAccessibilityPostNotification.LayoutChanged,target);
    }
    void ScrollTo(double y)
    {
        var inset=TableView.AdjustedContentInset;
        double height=TableView.Bounds.Height-inset.Top-inset.Bottom;
        double top=Math.Clamp(y,0,Math.Max(0,TableView.ContentSize.Height-height));
        TableView.SetContentOffset(new CGPoint(0,top-inset.Top),false);
        TableView.LayoutIfNeeded();
    }
    bool TurnPage(UIAccessibilityScrollDirection direction)
    {
        if(!active || loading!=null) return false;
        bool forward=direction==UIAccessibilityScrollDirection.Left;
        var inset=TableView.AdjustedContentInset;
        double top=TableView.ContentOffset.Y+inset.Top;
        double height=TableView.Bounds.Height-inset.Top-inset.Bottom;
        if(height<44) return false;
        double delta=Math.Max(height*.55,height-UI.BodyFont.LineHeight*2);
        ScrollTo(top+(forward?delta:-delta));
        double y=TableView.ContentOffset.Y+inset.Top;
        if(Math.Abs(y-top)<1) {
            UI.Say(forward?"已到书末":"已到书首");
            return false;
        }
        var visible=TableView.IndexPathsForVisibleRows?.OrderBy(p=>p.Section).ThenBy(p=>p.Row).ToArray();
        if(visible is not {Length:>0}) return false;
        var path=visible.FirstOrDefault(p=>TableView.RectForRowAtIndexPath(p).Y>=y-1)??visible[0];
        if(current==null) SelectPosition(path.Section,path.Row);
        UIAccessibility.PostNotification(UIAccessibilityPostNotification.PageScrolled,
            new NSString($"{book.Chapters[path.Section].Title}，第 {path.Row+1} 段"));
        return true;
    }
}