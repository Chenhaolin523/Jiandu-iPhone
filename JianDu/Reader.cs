using Foundation;
using UIKit;
using AVFoundation;
using ReadBox;
using static State;

sealed class SpeechEvents(Action<AVSpeechUtterance> finished) : AVSpeechSynthesizerDelegate
{
    public override void DidFinishSpeechUtterance(AVSpeechSynthesizer s,AVSpeechUtterance u) => finished(u);
}

class Reader : UITableViewController
{
    readonly Book book;
    readonly AVSpeechSynthesizer synth=new();
    readonly SpeechEvents events;
    readonly UIBarButtonItem play;
    readonly List<NSObject> observers=[];
    readonly HashSet<int> marked=[];
    AVSpeechUtterance? current;
    CancellationTokenSource? loading;
    NSTimer? sleep;
    int chapter,row;
    long started;
    bool active,paused;
    string[] Lines=>book.Chapters[chapter].Paragraphs;
    bool Paged=>Screens.Option("mode",2)==1;

    public Reader(Book book,int chapter,int row) : base(UITableViewStyle.Plain)
    {
        this.book=book;
        this.chapter=chapter;
        this.row=Math.Clamp(row,0,Lines.Length-1);
        HidesBottomBarWhenPushed=true;
        events=new SpeechEvents(u=>BeginInvokeOnMainThread(()=> {
            if (current?.Handle!=u.Handle || !active) return;
            if(row+1<Lines.Length) Speak(row+1);
            else if(chapter+1<book.Chapters.Length) Change(chapter+1,0,true);
            else { Stop(); UI.Say("已读完全书"); }
        }));
        synth.Delegate=events;
        play=new("朗读",UIBarButtonItemStyle.Plain,(_,_)=>Toggle());
        NavigationItem.RightBarButtonItem=new UIBarButtonItem("目录",UIBarButtonItemStyle.Plain,(_,_)=>this.Push(Screens.Contents(book,Choose)));
        NavigationItem.BackButtonTitle="正文";
        ToolbarItems=[new("上章",UIBarButtonItemStyle.Plain,(_,_)=>Change(chapter-1,0)),
            new(UIBarButtonSystemItem.FlexibleSpace),play,new(UIBarButtonSystemItem.FlexibleSpace),
            new("下章",UIBarButtonItemStyle.Plain,(_,_)=>Change(chapter+1,0)),
            new(UIBarButtonSystemItem.FlexibleSpace),new("更多",UIBarButtonItemStyle.Plain,(_,_)=>Menu())];
    }
    void Choose(Page p,int c,int r)
    {
        if (c<0 || c>=book.Chapters.Length) return;
        p.Work("正在打开章节",async ct=>{
            await Screens.EnsureChapter(book,c,ct);
            ct.ThrowIfCancellationRequested();
            chapter=c;row=Math.Clamp(r,0,Lines.Length-1);
            p.NavigationController!.PopToViewController(this,UI.Animate);
        });
    }
    public override void ViewWillAppear(bool animated)
    {
        base.ViewWillAppear(animated);
        NavigationController?.SetToolbarHidden(false,false);
        OverrideUserInterfaceStyle=Screens.Option("paper",3) switch {1=>UIUserInterfaceStyle.Light,2=>UIUserInterfaceStyle.Dark,_=>UIUserInterfaceStyle.Unspecified};
        TableView.SeparatorStyle=UITableViewCellSeparatorStyle.None;
        TableView.EstimatedRowHeight=92;
        TableView.RowHeight=UITableView.AutomaticDimension;
        TableView.PagingEnabled=Paged&&!UIAccessibility.IsVoiceOverRunning;
        UpdatePage();
    }
    void UpdatePage()
    {
        Title=book.Chapters[chapter].Title;
        ToolbarItems![0].Enabled=chapter>0;
        ToolbarItems![4].Enabled=chapter+1<book.Chapters.Length;
        marked.Clear();
        foreach(var m in Db.Marks(book.Id).Where(m=>m.Chapter==chapter)) marked.Add(m.Row);
        TableView.ReloadData();
        if(active) { Save(row,true); if(current==null) Reveal(true); }
    }
    public override void ViewDidAppear(bool animated)
    {
        base.ViewDidAppear(animated);
        active=true;
        State.MagicTap=()=> {
            if(!active || PresentedViewController!=null) return false;
            Toggle();return true;
        };
        started=Environment.TickCount64;
        Save(row,true);
        Reveal(true);
        var nc=NSNotificationCenter.DefaultCenter;
        observers.Add(nc.AddObserver(UIView.VoiceOverStatusDidChangeNotification,_=>{
            TableView.PagingEnabled=Paged&&!UIAccessibility.IsVoiceOverRunning;
        }));
        observers.Add(nc.AddObserver(UIView.ElementFocusedNotification,n=>{
            if (current==null && n.UserInfo?[UIView.FocusedElementKey] is UITableViewCell cell &&
                TableView.IndexPathForCell(cell) is { } index) Save(index.Row);
        }));
        observers.Add(UIApplication.Notifications.ObserveWillResignActive((_,_)=> {
            RecordTime(); Stop();
        }));
        observers.Add(UIApplication.Notifications.ObserveDidBecomeActive((_,_)=>started=Environment.TickCount64));
    }
    public override void ViewWillDisappear(bool animated)
    {
        active=false;
        State.MagicTap=null;
        loading?.Cancel();
        Stop();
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
        if(focus) UI.Focus(TableView,row);
        else TableView.ScrollToRow(NSIndexPath.FromRowSection(row,0),UITableViewScrollPosition.Middle,false);
    }
    public override string TitleForHeader(UITableView table,nint section)=>book.Chapters[chapter].Title;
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
        cell.AccessibilityTraits=UIAccessibilityTrait.StaticText | UIAccessibilityTrait.Button;
        cell.AccessibilityLabel=Lines[n];
        cell.AccessibilityHint="打开本段的朗读和书签操作";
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
            if (book.Chapters[c].Paragraphs.Length==0) {NavigationItem.Prompt="正在加载章节";UI.Say("正在加载章节");}
            await Screens.EnsureChapter(book,c,task.Token);
            if(!active || task.IsCancellationRequested || (listening && current==null)) return;
            chapter=c;row=n;
            UpdatePage();
            if(listening) Speak(n);
        } catch(Exception ex) {
            Stop();
            if(active && !task.IsCancellationRequested) this.Notice("未能切换章节",ex.Message);
        } finally { loading=null;NavigationItem.Prompt=null; }
    }
    void Toggle()
    {
        if(loading!=null) { Stop();loading.Cancel();return; }
        if(current==null){Start(row);return;}
        if(paused) {
            if(synth.ContinueSpeaking()){paused=false;play.Title="暂停";}
            else Start(row);
        } else if(synth.PauseSpeaking(AVSpeechBoundary.Immediate)) {
            paused=true;play.Title="继续";
        } else Stop();
    }
    void Start(int n)
    {
        Stop();
        int minutes=Screens.Minutes[Screens.Option("sleep",Screens.Minutes.Length)];
        if(minutes>0) sleep=NSTimer.CreateScheduledTimer(TimeSpan.FromMinutes(minutes),_=>{Stop();UI.Say("定时已结束");});
        Speak(n);
    }
    void Speak(int n)
    {
        Save(n);
        if(!UIAccessibility.IsVoiceOverRunning) Reveal(false);
        var u=AVSpeechUtterance.FromString(Lines[n]);
        u.Voice=AVSpeechSynthesisVoice.FromLanguage("zh-CN");
        u.Rate=AVSpeechUtterance.DefaultSpeechRate*Screens.Speeds[Screens.Option("speed",Screens.Speeds.Length)];
        current=u;
        play.Title="暂停";
        synth.SpeakUtterance(u);
    }
    void Stop()
    {
        sleep?.Invalidate();sleep?.Dispose();sleep=null;
        current=null;paused=false;
        synth.StopSpeaking(AVSpeechBoundary.Immediate);
        play.Title="朗读";
    }
}
