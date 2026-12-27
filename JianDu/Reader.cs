using Foundation;
using UIKit;
using AVFoundation;
using ReadBox;
using static State;

sealed class SpeechEvents(Action<AVSpeechUtterance> finished) : AVSpeechSynthesizerDelegate
{
    public override void DidFinishSpeechUtterance(AVSpeechSynthesizer s,AVSpeechUtterance u) => finished(u);
}

partial class Reader : UITableViewController
{
    readonly Book book;
    AVSpeechSynthesizer? synth;
    readonly SpeechEvents events;
    readonly UIBarButtonItem play;
    readonly List<NSObject> observers=[];
    readonly HashSet<int> marked=[];
    AVSpeechUtterance? current;
    CancellationTokenSource? loading;
    NSTimer? sleep;
    int chapter,row;
    long started;
    bool active,paused,compact;
    bool reflowing;
    double priorWidth;
    readonly UIBarButtonItem previous,next,more;
    UIAccessibilityCustomRotor? bookmarkRotor;
    string[] Lines=>book.Chapters[chapter].Paragraphs;
    bool Paged=>Screens.Option("mode",2)==1 && !UI.Large && !UIAccessibility.IsSwitchControlRunning;
    void Arrange()
    {
        double width=TableView.Bounds.Width-TableView.SafeAreaInsets.Left-TableView.SafeAreaInsets.Right;
        bool reduce=UI.Large || width<365;
        if(ToolbarItems is {Length:>0} && compact==reduce) return;
        compact=reduce;
        UIBarButtonItem Gap()=>new(UIBarButtonSystemItem.FlexibleSpace);
        ToolbarItems=compact?[Gap(),play,Gap(),more,Gap()]:[previous,Gap(),play,Gap(),next,Gap(),more];
    }
    public override void ViewDidLayoutSubviews()
    {
        base.ViewDidLayoutSubviews();
        double width=TableView.Bounds.Width;
        if(width<=0 || width==priorWidth) return;
        bool rotated=priorWidth>0;
        priorWidth=width;
        Arrange();
        if(rotated && active) Reflow();
    }
    void Reflow()
    {
        if(reflowing) return;
        reflowing=true;
        BeginInvokeOnMainThread(()=>{
            try {
                if(!active) return;
                UI.Layout(TableView);
                Arrange();
                TableView.ReloadData();
                Reveal(current==null);
            } finally {reflowing=false;}
        });
    }

    public Reader(Book book,int chapter,int row) : base(UITableViewStyle.Grouped)
    {
        this.book=book;
        this.chapter=chapter;
        this.row=Math.Clamp(row,0,Lines.Length-1);
        HidesBottomBarWhenPushed=true;
        events=new SpeechEvents(u=>BeginInvokeOnMainThread(()=> {
            if (current?.Handle!=u.Handle || !active || paused) return;
            if(row+1<Lines.Length) Speak(row+1);
            else if(chapter+1<book.Chapters.Length) Change(chapter+1,0,true);
            else { Stop(); UI.Say("已读完全书"); }
        }));
        play=new("朗读",UIBarButtonItemStyle.Plain,(_,_)=>Toggle());
        NavigationItem.RightBarButtonItem=new UIBarButtonItem("目录",UIBarButtonItemStyle.Plain,(_,_)=>this.Push(Screens.Contents(book,Choose)));
        NavigationItem.BackButtonTitle="正文";
        previous=new("上一章",UIBarButtonItemStyle.Plain,(_,_)=>Change(chapter-1,0));
        next=new("下一章",UIBarButtonItemStyle.Plain,(_,_)=>Change(chapter+1,0));
        more=new("更多",UIBarButtonItemStyle.Plain,(_,_)=>Menu());
        more.AccessibilityHint="章节导航、书签、阅读和听书设置";
        play.AccessibilityIdentifier="reader.speech";
        more.AccessibilityIdentifier="reader.more";
    }
    void Choose(Page p,int c,int r)
    {
        if (c<0 || c>=book.Chapters.Length) return;
        p.Work("正在打开章节",async ct=>{
            await Screens.EnsureChapter(book,c,ct);
            ct.ThrowIfCancellationRequested();
            if(p.NavigationController is not {} nav || nav.TopViewController!=p || NavigationController!=nav) return;
            chapter=c;row=Math.Clamp(r,0,Lines.Length-1);
            nav.PopToViewController(this,UI.Animate);
        });
    }
    public override void ViewWillAppear(bool animated)
    {
        base.ViewWillAppear(animated);
        NavigationController?.SetToolbarHidden(false,false);
        OverrideUserInterfaceStyle=Screens.Option("paper",3) switch {1=>UIUserInterfaceStyle.Light,2=>UIUserInterfaceStyle.Dark,_=>UIUserInterfaceStyle.Unspecified};
        TableView.BackgroundColor=UIColor.SystemBackground;
        TableView.SeparatorStyle=UITableViewCellSeparatorStyle.None;
        UI.Layout(TableView);
        TableView.AccessibilityIdentifier="reader.paragraphs";
        Arrange();
        bookmarkRotor ??= new UIAccessibilityCustomRotor("本章书签",predicate=>{
            int origin=row;
            if(predicate.CurrentItem?.TargetElement is UITableViewCell cell && TableView.IndexPathForCell(cell) is {} at) origin=at.Row;
            int i=predicate.SearchDirection==UIAccessibilityCustomRotorDirection.Next
                ?marked.Where(n=>n>origin).DefaultIfEmpty(-1).Min()
                :marked.Where(n=>n<origin).DefaultIfEmpty(-1).Max();
            if(i<0 || i>=Lines.Length) return null;
            var path=NSIndexPath.FromRowSection(i,0);
            TableView.ScrollToRow(path,UITableViewScrollPosition.Top,false);
            TableView.LayoutIfNeeded();
            return TableView.CellAt(path) is {} target ? new UIAccessibilityCustomRotorItemResult(target,null) : null;
        });
        TableView.SetAccessibilityCustomRotors([bookmarkRotor]);
        TableView.RowHeight=UITableView.AutomaticDimension;
        TableView.PagingEnabled=false;
        UpdatePage();
    }
    void UpdatePage()
    {
        Title=book.Title;
        previous.Enabled=chapter>0;
        next.Enabled=chapter+1<book.Chapters.Length;
        marked.Clear();
        foreach(var m in Db.Marks(book.Id).Where(m=>m.Chapter==chapter)) marked.Add(m.Row);
        TableView.ReloadData();
        if(active) { Save(row,true); if(current==null) Reveal(true); }
    }
    public override void ViewDidAppear(bool animated)
    {
        base.ViewDidAppear(animated);
        active=true;
        ObserveAudio();
        State.MagicTap=()=> {
            if(!active || PresentedViewController!=null) return false;
            Toggle();return true;
        };
        started=Environment.TickCount64;
        Save(row,true);
        Reveal(true);
        var nc=NSNotificationCenter.DefaultCenter;
        observers.Add(UIApplication.Notifications.ObserveContentSizeCategoryChanged((_,_)=>Reflow()));
        observers.Add(nc.AddObserver(UIView.SwitchControlStatusDidChangeNotification,_=>Reflow()));
        observers.Add(nc.AddObserver(UIView.VoiceOverStatusDidChangeNotification,_=>Reflow()));
        observers.Add(nc.AddObserver(UIView.ElementFocusedNotification,n=>{
            if (!reflowing && current==null && n.UserInfo?[UIView.FocusedElementKey] is UITableViewCell cell &&
                TableView.IndexPathForCell(cell) is { } index) Save(index.Row);
        }));
        observers.Add(UIApplication.Notifications.ObserveWillResignActive((_,_)=> {
            RecordTime();
        }));
        observers.Add(UIApplication.Notifications.ObserveDidBecomeActive((_,_)=>{
            started=Environment.TickCount64;
            if(current!=null && !Expired()) Reveal(false);
        }));
    }
    public override void ViewWillDisappear(bool animated)
    {
        active=false;
        State.MagicTap=null;
        loading?.Cancel();
        Stop();
        if(synth!=null) {synth.Delegate=null;synth.Dispose();synth=null;}
        RecordTime();
        foreach(var obs in observers) {NSNotificationCenter.DefaultCenter.RemoveObserver(obs);obs.Dispose();}
        observers.Clear();
        base.ViewWillDisappear(animated);
    }
    void RecordTime()
    {
        if (started!=0) Db.Count(book.Id,(Environment.TickCount64-started)/1000);
        started=0;
    }
    void Save(int n,bool force=false)
    {
        if (n<0 || n>=Lines.Length || (n==row && !force)) return;
        row=n; Db.Move(book.Id,chapter,n);
    }
    double dragStart;
    [Export("scrollViewWillBeginDragging:")]
    public void BeginDrag(UIScrollView view)=>dragStart=view.ContentOffset.Y;
    [Export("scrollViewWillEndDragging:withVelocity:targetContentOffset:")]
    public void EndDrag(UIScrollView view,CoreGraphics.CGPoint velocity,ref CoreGraphics.CGPoint target)
    {
        if(!Paged || UIAccessibility.IsVoiceOverRunning || current!=null) return;
        var inset=view.AdjustedContentInset;
        double height=view.Bounds.Height-inset.Top-inset.Bottom;
        double start=dragStart+inset.Top;
        double delta=target.Y-dragStart;
        if(height<120 || Math.Abs(delta)<15) return;
        // Prefer a complete paragraph at the top. Keep overlapping lines for a paragraph taller than the screen.
        double distance=Math.Max(height/2,height-Math.Max(60,UI.BodyFont.LineHeight*3));
        double wanted=Math.Clamp(start+Math.Sign(delta)*distance,0,Math.Max(0,view.ContentSize.Height-height));
        if(wanted>0 && TableView.IndexPathForRowAtPoint(new CoreGraphics.CGPoint(view.Bounds.Width/2,wanted)) is {} path) {
            var rect=TableView.RectForRowAtIndexPath(path);
            double boundary=delta>0?rect.Y:rect.Y+rect.Height;
            if(Math.Abs(boundary-start)>height*.25 && Math.Sign(boundary-start)==Math.Sign(delta)) wanted=boundary;
        }
        target=new CoreGraphics.CGPoint(target.X,wanted-inset.Top);
    }
    [Export("scrollViewDidEndDecelerating:")]
    public void ScrollEnd(UIScrollView view)=>RememberScroll();
    [Export("scrollViewDidEndDragging:willDecelerate:")]
    public void DragEnd(UIScrollView view,bool decelerate) { if(!decelerate) RememberScroll(); }
    void RememberScroll()
    {
        if(active && current==null && !UIAccessibility.IsVoiceOverRunning &&
            TableView.IndexPathsForVisibleRows is {Length:>0} paths) Save(paths.Min(p=>p.Row));
    }
    void Reveal(bool focus)
    {
        if(focus && row==0) {
            TableView.LayoutIfNeeded();
            TableView.SetContentOffset(new CoreGraphics.CGPoint(0,-TableView.AdjustedContentInset.Top),false);
            TableView.LayoutIfNeeded();
            if(UIAccessibility.IsVoiceOverRunning && TableView.GetHeaderView(0) is {} heading)
                UIAccessibility.PostNotification(UIAccessibilityPostNotification.LayoutChanged,heading);
        }
        else if(focus) UI.Focus(TableView,row);
        else TableView.ScrollToRow(NSIndexPath.FromRowSection(row,0),UITableViewScrollPosition.Middle,false);
    }
    public override UIView GetViewForHeader(UITableView table,nint section)
    {
        var header=table.DequeueReusableHeaderFooterView("chapter") ?? new UITableViewHeaderFooterView(new NSString("chapter"));
        var title=book.Chapters[chapter].Title;
        var content=UI.Text(title);
        content.TextProperties.Color=UIColor.Label;
        content.TextProperties.Font=UIFont.PreferredHeadline ?? UI.BodyFont;
        header.ContentConfiguration=content;
        header.IsAccessibilityElement=true;
        header.AccessibilityLabel=title;
        header.AccessibilityTraits=UIAccessibilityTrait.Header;
        header.AccessibilityIdentifier="reader.chapterTitle";
        return header;
    }
    public override nint RowsInSection(UITableView table,nint section)=>Lines.Length;
    public override UITableViewCell GetCell(UITableView table,NSIndexPath path)
    {
        int n=path.Row;
        var cell=table.DequeueReusableCell("paragraph")??new UITableViewCell(UITableViewCellStyle.Default,"paragraph");
        var content=UI.Text(Lines[n]);
        content.TextProperties.Font=Screens.Option("font",3) switch {
            1=>UIFont.PreferredTitle3 ?? UI.BodyFont,2=>UIFont.PreferredTitle2 ?? UI.BodyFont,_=>UI.BodyFont
        };
        cell.ContentConfiguration=content;
        cell.IsAccessibilityElement=true;
        cell.AccessibilityIdentifier=$"reader.chapter.{chapter}.paragraph.{n}";
        cell.AccessibilityTraits=UIAccessibilityTrait.StaticText;
        cell.AccessibilityLabel=Lines[n];
        cell.AccessibilityHint=null;
        Configure(cell,n);
        return cell;
    }
    void Configure(UITableViewCell cell,int n)
    {
        bool saved=marked.Contains(n);
        cell.Accessory=saved?UITableViewCellAccessory.Checkmark:UITableViewCellAccessory.None;
        cell.AccessibilityValue=saved?"已加书签":null;
        UIAccessibilityCustomAction Do(string name,Action act)=>new(name,(UIAccessibilityCustomActionHandler)(_=>{act();return true;}));
        var actions=new List<UIAccessibilityCustomAction> {
            Do(saved?"删除书签":"添加书签",()=>Bookmark(n)),
            Do("从本段朗读",()=>Start(n)),
            Do("查看阅读位置",()=>UI.Say($"第 {chapter+1} 章，共 {book.Chapters.Length} 章。第 {n+1} 段，共 {Lines.Length} 段")),
            Do("打开目录",()=>this.Push(Screens.Contents(book,Choose)))
        };
        if(chapter+1<book.Chapters.Length) actions.Add(Do("下一章",()=>Change(chapter+1,0)));
        if(chapter>0) actions.Add(Do("上一章",()=>Change(chapter-1,0)));
        cell.AccessibilityCustomActions=actions.ToArray();
    }
    void Bookmark(int n)
    {
        var line=Lines[n];
        int len=Math.Min(40,line.Length);
        if (len<line.Length && char.IsLowSurrogate(line[len])) len--;
        var mark=new Mark(chapter,n,line[..len]);
        if(marked.Contains(n)){Db.Remove(book.Id,mark);marked.Remove(n);}
        else {Db.Add(book.Id,mark);marked.Add(n);}
        if(TableView.CellAt(NSIndexPath.FromRowSection(n,0)) is {} cell) Configure(cell,n);
        UI.Say(marked.Contains(n)?"已添加书签":"已删除书签");
    }
    public override void RowSelected(UITableView table,NSIndexPath path)
    {
        table.DeselectRow(path,false);
        Stop();
        int n=path.Row;
        Save(n);
        var alert=UIAlertController.Create($"第 {n+1} 段",null,UIAlertControllerStyle.Alert);
        alert.AddAction(UIAlertAction.Create(marked.Contains(n)?"删除书签":"添加书签",UIAlertActionStyle.Default,_=>Bookmark(n)));
        alert.AddAction(UIAlertAction.Create("从本段朗读",UIAlertActionStyle.Default,_=>Start(n)));
        alert.AddAction(UIAlertAction.Create("取消",UIAlertActionStyle.Cancel,null));
        PresentViewController(alert,UI.Animate,null);
    }
    void Menu()
    {
        int selected=row;
        var alert=UIAlertController.Create("阅读操作",$"第 {chapter+1} 章，共 {book.Chapters.Length} 章。第 {row+1} 段。",UIAlertControllerStyle.Alert);
        void Add(string title,Action run)=>alert.AddAction(UIAlertAction.Create(title,UIAlertActionStyle.Default,_=>BeginInvokeOnMainThread(run)));
        if(chapter>0) Add("上一章",()=>Change(chapter-1,0));
        if(chapter+1<book.Chapters.Length) Add("下一章",()=>Change(chapter+1,0));
        Add("跳到指定段落",()=>this.Input("跳到指定段落",$"请输入 1 到 {Lines.Length} 之间的段落编号",(selected+1).ToString(),text=>{
            if(!int.TryParse(text,out int target) || target<1 || target>Lines.Length) {
                this.Notice("段落编号超出范围",$"可输入 1 到 {Lines.Length}"); return;
            }
            Stop(); Save(target-1);Reveal(true);
        }));
        Add("查看书签",()=>this.Push(Screens.Marks(book,Choose)));
        Add(marked.Contains(selected)?"删除当前书签":"添加当前书签",()=>Bookmark(selected));
        Add("阅读与听书设置",()=>this.Push(Screens.Preferences()));
        if(current!=null) Add("停止朗读",Stop);
        alert.AddAction(UIAlertAction.Create("取消",UIAlertActionStyle.Cancel,null));
        PresentViewController(alert,UI.Animate,null);
    }
    async void Change(int c,int n,bool listening=false)
    {
        if (c<0 || c>=book.Chapters.Length || loading!=null) return;
        if(!listening) Stop();
        using var task=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        loading=task;
        try {
            if (book.Source!="" && book.Chapters[c].Paragraphs.Length==0 && !listening) {NavigationItem.Prompt="正在加载章节";UI.Say("正在加载章节");}
            await Screens.EnsureChapter(book,c,task.Token);
            if(!active || task.IsCancellationRequested || (listening && current==null)) return;
            if(listening && Expired()) return;
            chapter=c;row=n;
            UpdatePage();
            if(listening && !paused) Speak(n,announceChapter:true);
        } catch(Exception ex) {
            Stop();
            if(active) this.Notice("未能切换章节",task.IsCancellationRequested?"请求已取消或超时，请重试。":ex.Message);
        } finally { loading=null;NavigationItem.Prompt=null; }
    }
    public override UIKeyCommand[] KeyCommands => [
        UIKeyCommand.Create(new NSString("b"),UIKeyModifierFlags.Command,new ObjCRuntime.Selector("readBoxBookmark:")),
        UIKeyCommand.Create(new NSString("r"),UIKeyModifierFlags.Command,new ObjCRuntime.Selector("readBoxSpeech:")),
        UIKeyCommand.Create(UIKeyCommand.LeftArrow,UIKeyModifierFlags.Command,new ObjCRuntime.Selector("readBoxPrevious:")),
        UIKeyCommand.Create(UIKeyCommand.RightArrow,UIKeyModifierFlags.Command,new ObjCRuntime.Selector("readBoxNext:"))
    ];
    [Export("readBoxBookmark:")] public void KeyboardBookmark(UIKeyCommand cmd)=>Bookmark(row);
    [Export("readBoxSpeech:")] public void KeyboardSpeech(UIKeyCommand cmd)=>Toggle();
    [Export("readBoxPrevious:")] public void KeyboardPrevious(UIKeyCommand cmd)=>Change(chapter-1,0);
    [Export("readBoxNext:")] public void KeyboardNext(UIKeyCommand cmd)=>Change(chapter+1,0);
}