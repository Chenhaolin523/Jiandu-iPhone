using CoreAnimation;
using CoreGraphics;
using Foundation;
using Microsoft.Data.Sqlite;
using UIKit;
using ReadBox;
using static State;

sealed class DownloadJob(Book book)
{
    long started;
    int since;
    readonly HashSet<int> saved=[],skipped=[];
    public Book Book {get;private set;}=book;
    public SortedSet<int> Left {get;}=[];
    public int Saved=>saved.Count;
    public int Skipped=>skipped.Count;
    // Why it stopped. The job stays, so that it can go on from the same chapter.
    public string? Problem {get;set;}
    public int Total=>Left.Count+Saved+Skipped;
    public float Share=>Total==0?0:(Saved+Skipped)/(float)Total;
    public int Percent=>(int)(Share*100);
    public string Count=>$"已下载 {Saved} 章，共 {Total} 章"+(Skipped==0?"":$"，{Skipped} 章未能读取");
    // The table of contents may have grown since the job began. Chapters that failed before get another chance.
    public void Add(Book latest,IEnumerable<int> missing)
    {
        Book=latest;
        Left.UnionWith(missing.Where(i=>!saved.Contains(i)));
        skipped.ExceptWith(Left);
        Problem=null;
    }
    public void Begin() { started=Environment.TickCount64;since=0;Problem=null; }
    public void Finish(int index,bool ok)
    {
        Left.Remove(index);
        since++;
        (ok?saved:skipped).Add(index);
    }
    // A few chapters are needed before the speed means anything.
    public string? Remaining {
        get {
            if(since<5 || Left.Count==0) return null;
            double minutes=(Environment.TickCount64-started)/60_000.0/since*Left.Count;
            return minutes<1?"剩余不到 1 分钟":minutes<60?$"大约还需 {Math.Ceiling(minutes)} 分钟":$"大约还需 {minutes/60:0.#} 小时";
        }
    }
}

// Everything here runs on the main thread, except fetching and storing a chapter.
sealed class DownloadCenter
{
    public static readonly DownloadCenter Shared=new();
    readonly List<DownloadJob> jobs=[];
    (DownloadJob Job,CancellationTokenSource Task)? running;
    bool suspended;
    nint background=UIApplication.BackgroundTaskInvalid;
    readonly NSObject[] observers;
    public event Action? Changed;
    // A job was added or came to an end, so pages that show what is saved should read it again.
    public event Action? JobsChanged;
    public DownloadJob? Current=>running?.Job??jobs.FirstOrDefault();
    public bool Active(DownloadJob job)=>running?.Job==job;
    public int Waiting=>Math.Max(0,jobs.Count-1);
    public DownloadJob? For(string id)=>jobs.Find(x=>x.Book.Id==id);

    DownloadCenter()
    {
        // iOS allows some extra time after leaving the app, and as much as needed while a book is read aloud.
        observers=[UIApplication.Notifications.ObserveDidEnterBackground((_,_)=>{
            if(running==null || background!=UIApplication.BackgroundTaskInvalid) return;
            background=UIApplication.SharedApplication.BeginBackgroundTask(()=>{
                EndBackground();
                CheckBackgroundWindow();
            });
            if(background==UIApplication.BackgroundTaskInvalid) CheckBackgroundWindow();
        }),UIApplication.Notifications.ObserveWillEnterForeground((_,_)=>{
            EndBackground();
            suspended=false;
            Next();
        })];
        AudioPlayer.Shared.StateChanged+=CheckBackgroundWindow;
    }
    void CheckBackgroundWindow()
    {
        if(UIApplication.SharedApplication.ApplicationState!=UIApplicationState.Background ||
            background!=UIApplication.BackgroundTaskInvalid) return;
        // Once the extra time is gone, run only during actual playback. Never keep audio alive for a download.
        bool wasSuspended=suspended;
        suspended=!AudioPlayer.Shared.IsPlaying;
        if(suspended) running?.Task.Cancel();
        else if(wasSuspended) Next();
    }
    void EndBackground()
    {
        if(background==UIApplication.BackgroundTaskInvalid) return;
        var task=background;
        background=UIApplication.BackgroundTaskInvalid;
        UIApplication.SharedApplication.EndBackgroundTask(task);
    }

    // The whole book, or a range of fifty including the current chapter.
    public async void Start(string id,int? from=null)
    {
        try {
            var (book,missing)=await Task.Run(()=>{
                using var db=new Library(DatabasePath,prepared:true);
                var open=db.Open(id,false);
                return (open,Offline.Missing(open,db.Downloaded(open),from));
            });
            if(Db.ShelfPosition(id)==null) { UI.Report("此书已从书架移除");return; }
            if(missing.Length==0) { UI.Report(from==null?"全书已下载":$"后面 {Offline.Ahead} 章已下载");return; }
            if(Db.FindSource(book.Source)==null) throw new InvalidDataException("请先恢复这本书对应的书源。");
            var job=For(id);
            if(job==null) jobs.Add(job=new DownloadJob(book));
            job.Add(book,missing);
            Next();
            // Another book may be downloading. One that stopped with an error does not hold up this one.
            if(Current==job) { DownloadSheet.Show(job);UI.Say($"开始下载《{book.Title}》，共 {job.Left.Count} 章",queue:true); }
            else UI.Report($"《{book.Title}》已加入下载队列");
            Changed?.Invoke();
            JobsChanged?.Invoke();
        } catch(Exception ex) { UI.Top()?.Notice("无法下载",ex.Message); }
    }
#if READBOX_PREVIEW
    // Exercise the real progress sheet and floating button without contacting a book source.
    internal DownloadJob PreviewJob(Book book)
    {
        var job=new DownloadJob(book);
        job.Add(book,[0,1]);
        job.Finish(0,true);
        jobs.Add(job);
        Changed?.Invoke();
        return job;
    }
#endif
    public void Continue(DownloadJob job)
    {
        job.Problem=null;
        Next();
        Changed?.Invoke();
    }
    public void Cancel(DownloadJob job,bool quiet=false)
    {
        if(!jobs.Remove(job)) return;
        if(running is {} now && now.Job==job) now.Task.Cancel();
        DownloadSheet.Close(job);
        if(!quiet) UI.Report("已取消下载，下载好的章节会保留");
        Changed?.Invoke();
        JobsChanged?.Invoke();
        Next();
    }
    // The book left the shelf, and its chapters with it.
    public void Forget(string id) { if(For(id) is {} job) Cancel(job,quiet:true); }

    async void Next()
    {
        if(UIApplication.SharedApplication.ApplicationState==UIApplicationState.Background &&
            background==UIApplication.BackgroundTaskInvalid && !AudioPlayer.Shared.IsPlaying) suspended=true;
        if(running!=null || suspended || jobs.Find(x=>x.Problem==null) is not {} job) {
            if(running==null) EndBackground();
            return;
        }
        using var task=new CancellationTokenSource();
        running=(job,task);
        job.Begin();
        Changed?.Invoke();
        string? problem=null;
        bool finished=false;
        try {
            var source=Db.FindSource(job.Book.Source)??throw new InvalidDataException("请先恢复这本书对应的书源。");
            var pace=new Pace(TimeSpan.FromSeconds(1),TimeSpan.FromMilliseconds(600));
            using var store=new Library(DatabasePath,prepared:true);
            var report=await Offline.Download(()=>job.Left.Count==0?null:job.Left.Min,(index,ct)=>Task.Run(async()=>{
                var chapter=await Web.Load(source,job.Book.Chapters[index],ct,pace.Wait).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if(!store.SaveDownloaded(job.Book.Id,index,chapter))
                    throw new InvalidOperationException("书籍已移除，或目录已更改。");
            },ct),(index,ok)=>{
                job.Finish(index,ok);
                Changed?.Invoke();
            },Task.Delay,task.Token);
            problem=report.Stopped;
            finished=problem==null;
        } catch(OperationCanceledException) {}
        catch(SqliteException) { problem="无法保存章节，请检查储存空间。"; }
        catch(Exception ex) { problem=ex.Message; }
        running=null;
        if(jobs.Contains(job)) {
            if(finished) {
                jobs.Remove(job);
                DownloadSheet.Close(job);
                UI.SuccessHaptic();
                UI.Report($"《{job.Book.Title}》下载完成"+(job.Skipped==0?"":$"，{job.Skipped} 章未能读取"));
            } else if(problem!=null) {
                job.Problem=problem;
                UI.Report($"《{job.Book.Title}》下载已停止，{problem}",queue:true);
            }
            if(finished || problem!=null) JobsChanged?.Invoke();
        }
        Changed?.Invoke();
        Next();
    }
}

// Progress in full. Hiding it, or swiping it away, leaves the floating button.
sealed class DownloadSheet : UIViewController
{
    static DownloadSheet? open;
    public static bool Visible=>open is {PresentingViewController:not null};
    readonly UIImageView cover=Look.CoverView();
    readonly UILabel title=UI.Label(UI.Bold(UIFont.PreferredTitle3),align:UITextAlignment.Center),
        state=UI.Label(UIFont.PreferredBody,align:UITextAlignment.Center),
        note=UI.Label(UIFont.PreferredFootnote,UI.DetailColor,align:UITextAlignment.Center);
    readonly UIProgressView bar=Look.Bar();
    readonly UILabel help=UI.Label(UIFont.PreferredFootnote,UI.DetailColor,align:UITextAlignment.Center);
    readonly UIButton resume,hide,cancel;
    readonly DownloadJob job;
    bool closing;

    DownloadSheet(DownloadJob job)
    {
        this.job=job;
        resume=UI.Pill("继续下载","arrow.clockwise",true,()=>DownloadCenter.Shared.Continue(job));
        hide=UI.Pill("隐藏",null,true,Leave);
        cancel=UI.Pill("取消下载",null,false,Cancel);
        ModalPresentationStyle=UIModalPresentationStyle.PageSheet;
        if(SheetPresentationController is {} sheet) {
            // Allow room for the title, status, and visible buttons. Extra-large text can still scroll.
            sheet.Detents=[UISheetPresentationControllerDetent.CreateLargeDetent()];
            sheet.PrefersGrabberVisible=true;
            sheet.PreferredCornerRadius=20;
        }
    }
    public static void Show()=>Show(DownloadCenter.Shared.Current);
    public static void Show(DownloadJob? job)
    {
        if(Visible || job==null || DownloadCenter.Shared.For(job.Book.Id)!=job ||
           UI.Top() is not {} owner || owner is UIAlertController) return;
        open=new DownloadSheet(job);
        owner.PresentViewController(open,UI.Animate,null);
    }
    public static void Close(DownloadJob job)
    {
        if(open is {} sheet && sheet.job==job) sheet.Leave();
    }
    void Leave()
    {
        if(closing) return;
        closing=true;
        DismissViewController(UI.Animate,null);
    }
    void Cancel()
    {
        Leave();
        DownloadCenter.Shared.Cancel(job);
    }
    public override bool AccessibilityPerformEscape() { Leave();return true; }
    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        View!.BackgroundColor=UIColor.SystemBackground;
        View.AccessibilityViewIsModal=true;
        cover.Image=BookArt.Cover(job.Book.Id,job.Book.Title,()=>Db.Cover(job.Book.Id),84,84*Look.CoverRatio,job.Book.Author);
        cover.Hidden=UI.Large;
        resume.Hidden=true;
        title.Text=job.Book.Title;
        title.IsAccessibilityElement=true;
        title.AccessibilityTraits=UIAccessibilityTrait.Header;
        state.IsAccessibilityElement=note.IsAccessibilityElement=help.IsAccessibilityElement=true;
        help.Text="为避免被书源限制，章节会逐章慢速下载。离开应用后下载可能暂停，回来会自动继续，听书时不受影响。";
        bar.IsAccessibilityElement=true;
        bar.AccessibilityLabel="下载进度";
        bar.AccessibilityTraits|=UIAccessibilityTrait.UpdatesFrequently;
        resume.AccessibilityIdentifier="download.resume";
        hide.AccessibilityIdentifier="download.hide";
        cancel.AccessibilityIdentifier="download.cancel";
        var stack=Look.Stack(UILayoutConstraintAxis.Vertical,10,UIStackViewAlignment.Center,cover,title,bar,state,note);
        stack.SetCustomSpacing(18,cover);
        stack.SetCustomSpacing(18,title);
        var scroll=new UIScrollView {TranslatesAutoresizingMaskIntoConstraints=false};
        scroll.AddSubview(stack);
        var buttons=Look.Stack(UILayoutConstraintAxis.Vertical,10,UIStackViewAlignment.Fill,resume,hide,cancel);
        View.AddSubview(scroll);
        stack.AddArrangedSubview(buttons);
        // Put the actions before the explanation so large text doesn't push them below it.
        stack.AddArrangedSubview(help);
        stack.SetCustomSpacing(18,buttons);
        stack.SetCustomSpacing(16,note);
        Look.Size(cover,84);
        var safe=View.SafeAreaLayoutGuide;
        var content=scroll.ContentLayoutGuide;
        NSLayoutConstraint.ActivateConstraints([
            scroll.TopAnchor.ConstraintEqualTo(safe.TopAnchor,20),
            scroll.LeadingAnchor.ConstraintEqualTo(safe.LeadingAnchor,24),
            scroll.TrailingAnchor.ConstraintEqualTo(safe.TrailingAnchor,-24),
            scroll.BottomAnchor.ConstraintEqualTo(safe.BottomAnchor,-12),
            stack.WidthAnchor.ConstraintEqualTo(scroll.FrameLayoutGuide.WidthAnchor),
            stack.LeadingAnchor.ConstraintEqualTo(content.LeadingAnchor),
            stack.TrailingAnchor.ConstraintEqualTo(content.TrailingAnchor),
            stack.TopAnchor.ConstraintEqualTo(content.TopAnchor,8),
            stack.BottomAnchor.ConstraintEqualTo(content.BottomAnchor,-8),
            bar.WidthAnchor.ConstraintEqualTo(stack.WidthAnchor),
            buttons.WidthAnchor.ConstraintEqualTo(stack.WidthAnchor)
        ]);
        Render();
    }
    public override void ViewWillAppear(bool animated)
    {
        base.ViewWillAppear(animated);
        DownloadCenter.Shared.Changed+=Render;
        Render();
    }
    public override void ViewDidDisappear(bool animated)
    {
        base.ViewDidDisappear(animated);
        DownloadCenter.Shared.Changed-=Render;
        if(open!=this) return;
        open=null;
        // The floating button takes over from here, and VoiceOver moves to it.
        if(UI.Window?.RootViewController is not RootTabController tabs) return;
        tabs.RefreshDownloads();
        tabs.ShowBubble(focus:DownloadCenter.Shared.Current!=null);
        BeginInvokeOnMainThread(SleepReturn.Ask);
    }
    void Render()
    {
        if(!IsViewLoaded || closing) return;
        var center=DownloadCenter.Shared;
        bar.Progress=job.Share;
        bar.AccessibilityValue=job.Percent+"%";
        state.Text=job.Problem==null?job.Count:"下载已停止";
        bool waits=job.Problem==null && !center.Active(job);
        var lines=new List<string>();
        if(job.Problem is {} problem) { lines.Add(problem);lines.Add(job.Count); }
        else if(waits) lines.Add("正在等待");
        else lines.Add(job.Remaining??"正在计算剩余时间");
        if(center.Waiting>0) lines.Add($"另有 {center.Waiting} 本书在等待");
        help.Hidden=job.Problem!=null;
        string text=string.Join("\n",lines);
        if(note.Text!=text) note.Text=text;
        // After an error, going on is the main command. Hiding stays available without the swipe.
        bool stopped=job.Problem!=null;
        if(resume.Hidden!=stopped) return;
        resume.Hidden=!stopped;
        UI.SetPill(hide,"隐藏",null,!stopped);
        if(stopped && UIAccessibility.IsVoiceOverRunning) UIAccessibility.PostNotification(UIAccessibilityPostNotification.LayoutChanged,state);
    }
}

// The hidden download: a small ring that floats above the bars, opens with a tap and moves out of the way with a drag.
sealed class DownloadBubble : UIButton
{
    public const float Size=62;
    readonly CAShapeLayer track=new(),ring=new();
    readonly UIVisualEffectView glass=new(UIBlurEffect.FromStyle(UIBlurEffectStyle.SystemThickMaterial)) {UserInteractionEnabled=false};
    readonly UILabel percent=new() {
        TextAlignment=UITextAlignment.Center,TextColor=UIColor.Label,AdjustsFontSizeToFitWidth=true,MinimumScaleFactor=.6f,IsAccessibilityElement=false
    };
    readonly UIImageView symbol=new(UIImage.GetSystemImage("arrow.down")) {
        ContentMode=UIViewContentMode.ScaleAspectFit,TintColor=UIColor.Label,IsAccessibilityElement=false
    };
    public Action? SwitchSide;
    public Func<bool>? OnLeft;
    string offered="";
    public DownloadBubble() : base(new CGRect(0,0,Size,Size))
    {
        Layer.ShadowColor=UIColor.Black.CGColor;
        Layer.ShadowOpacity=.2f;
        Layer.ShadowRadius=8;
        Layer.ShadowOffset=new CGSize(0,3);
        glass.Frame=Bounds;
        glass.Layer.CornerRadius=Size/2;
        glass.ClipsToBounds=true;
        AddSubview(glass);
        symbol.Frame=new CGRect(Size/2-7,13,14,14);
        percent.Frame=new CGRect(9,28,Size-18,18);
        percent.Font=UIFont.MonospacedDigitSystemFontOfSize(14,UIFontWeight.Semibold) ?? UI.BodyFont;
        AddSubview(symbol);
        AddSubview(percent);
        using var circle=UIBezierPath.FromArc(new CGPoint(Size/2,Size/2),Size/2-4,(nfloat)(-Math.PI/2),(nfloat)(Math.PI*1.5),true);
        foreach(var line in new[]{track,ring}) {
            line.Path=circle.CGPath;
            line.FillColor=UIColor.Clear.CGColor;
            line.LineWidth=4;
            line.LineCap=CAShapeLayer.CapRound;
            Layer.AddSublayer(line);
        }
        using var outline=UIBezierPath.FromOval(Bounds);
        Layer.ShadowPath=outline.CGPath;
        IsAccessibilityElement=true;
        AccessibilityIdentifier="download.bubble";
        this.SetInputLabels("下载","下载进度");
        ShowsLargeContentViewer=true;
        AddInteraction(new UILargeContentViewerInteraction(null));
        TouchUpInside+=(_,_)=>DownloadSheet.Show();
        // Holding it offers the same commands as VoiceOver's actions. Dragging has an equivalent there too.
        Menu=UIMenu.Create("",[UIDeferredMenuElement.CreateUncached(done=>done(Commands().Select(x=>{
            var action=UIAction.Create(x.Title,UIImage.GetSystemImage(x.Symbol),null,_=>NSRunLoop.Main.BeginInvokeOnMainThread(x.Run));
            if(x.Destructive) action.Attributes=UIMenuElementAttributes.Destructive;
            return (UIMenuElement)action;
        }).ToArray()))]);
    }
    (string Title,string Symbol,bool Destructive,Action Run)[] Commands()
    {
        var center=DownloadCenter.Shared;
        var list=new List<(string,string,bool,Action)> {("展开下载进度","arrow.up.left.and.arrow.down.right",false,DownloadSheet.Show)};
        bool left=OnLeft?.Invoke()==true;
        list.Add((left?"移到右侧":"移到左侧",left?"arrow.right":"arrow.left",false,()=>SwitchSide?.Invoke()));
        if(center.Current is {} job) list.Add(("取消下载","xmark",true,()=>center.Cancel(job)));
        return list.ToArray();
    }
    public void Render(DownloadJob job)
    {
        bool stopped=job.Problem!=null;
        track.StrokeColor=UIColor.SystemFill.GetResolvedColor(TraitCollection).CGColor;
        ring.StrokeColor=(stopped?UIColor.SystemRed:UI.Accent).GetResolvedColor(TraitCollection).CGColor;
        CATransaction.Begin();
        CATransaction.DisableActions=true;
        ring.StrokeEnd=stopped?1:Math.Max(.02f,job.Share);
        CATransaction.Commit();
        percent.Text=job.Percent+"%";
        symbol.Image=UIImage.GetSystemImage(stopped?"exclamationmark":"arrow.down");
        symbol.TintColor=stopped?UIColor.SystemRed:UIColor.Label;
        string label=stopped?$"《{job.Book.Title}》下载已停止":$"正在下载《{job.Book.Title}》";
        if(AccessibilityLabel!=label) AccessibilityLabel=label;
        string value=stopped?job.Problem!:job.Percent+"%";
        if(AccessibilityValue!=value) { AccessibilityValue=value;LargeContentTitle=label+"，"+value; }
        AccessibilityHint="展开下载进度";
        // Not UpdatesFrequently: a listener whose focus rests here would hear every single percent.
        AccessibilityTraits=UIAccessibilityTrait.Button;
        // Replacing the actions resets the rotor, so they change only when their words do.
        var commands=Commands();
        string words=string.Join("\n",commands.Select(x=>x.Title))+job.Book.Id;
        if(words==offered) return;
        offered=words;
        AccessibilityCustomActions=commands.Skip(1).Select(x=>new UIAccessibilityCustomAction(x.Title,
            (UIAccessibilityCustomActionHandler)(_=>{x.Run();return true;}))).ToArray();
    }
}

// Asks every online book on the shelf for new chapters. The shelf stays usable meanwhile.
static class UpdateCheck
{
    public const string RowName="正在检查更新";
    static CancellationTokenSource? running;
    static int done,total;
    public static bool Running=>running!=null;
    public static event Action<Book>? CatalogChanged;
    public static void Updated(Book fresh)
    {
        AudioPlayer.Shared.Extend(fresh);
        CatalogChanged?.Invoke(fresh);
    }
    public static string Status=>$"已完成 {done} 本，共 {total} 本";
    public static void Cancel()=>running?.Cancel();
    // From the + menu or by pulling the shelf down. The progress row takes over from the pulled spinner, so the check
    // can be watched and stopped while the shelf is used.
    public static async void Run(Page shelf,bool pulled=false)
    {
        if(running!=null) { UI.Report($"{RowName}，{Status}");return; }
        var books=Db.Shelf().Where(e=>e.Source!="").ToArray();
        if(books.Length==0) {
            shelf.RefreshInPlace();
            if(pulled) UI.SuccessHaptic();
            UI.Report(pulled?"已刷新":"书架上没有在线书籍，不需要检查更新");
            return;
        }
        using var task=new CancellationTokenSource();
        running=task;
        done=0;total=books.Length;
        shelf.RefreshInPlace();
        UI.Say($"正在检查 {total} 本书的更新",queue:true);
        UpdateResult[] results=[];
        string? failure=null;
        try {
            string path=DatabasePath;
            var sources=books.Select(b=>b.Source).Distinct().ToDictionary(url=>url,url=>Db.FindSource(url));
            results=await Task.Run(()=>Offline.CheckUpdates(books,async (entry,pace,ct)=>{
                var source=sources[entry.Source]??throw new InvalidDataException("对应的书源已移除");
                using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(90));
                using var db=new Library(path,prepared:true);
                var known=db.Open(entry.Id,false);
                var fresh=Offline.Merge(known,await Web.Details(new Result(source,known.Title,known.Author,known.Url,known.Intro),limit.Token,pace.Wait).ConfigureAwait(false));
                limit.Token.ThrowIfCancellationRequested();
                int added=db.SaveUpdate(fresh,markNew:true)??0;
                if(added==0) return 0;
                shelf.BeginInvokeOnMainThread(()=>Updated(fresh));
                return added;
            },count=>shelf.BeginInvokeOnMainThread(()=>{
                if(running!=task) return;
                done=Math.Max(done,count);
                shelf.UpdateDetail(RowName,Status);
            }),task.Token),task.Token);
        } catch(OperationCanceledException) {}
        catch(Exception ex) { failure=ex.Message; }
        running=null;
        shelf.RefreshInPlace();
        if(failure!=null) { shelf.Notice("检查未完成",failure);return; }
        if(task.IsCancellationRequested) { UI.Report("已停止检查更新");return; }
        var news=results.Where(x=>x.Added>0).ToArray();
        var failed=results.Where(x=>x.Problem!=null).ToArray();
        if(failed.Length==results.Length) {
            // Nothing was refreshed, so this must not sound like success.
            shelf.Notice("未能刷新",failed.Select(x=>x.Problem).Distinct().Count()==1?failed[0].Problem+"，请稍后再试。"
                :string.Join("\n",failed.Select(x=>$"《{x.Entry.Title}》{x.Problem}")));
            return;
        }
        string summary="已刷新，"+(news.Length>0?$"{news.Length} 本书有更新，共新增 {news.Sum(x=>x.Added)} 章"
            :failed.Length==0?"所有书籍都是最新":"没有发现新章节");
        // The same crisp double tap as removing a book.
        UI.SuccessHaptic();
        if(failed.Length==0) UI.Report(summary,queue:true);
        else {
            summary+=$"，{failed.Length} 本未能检查";
            // An alert only where the check was started. Elsewhere it would interrupt reading.
            if(UI.Top()==shelf.TabBarController && shelf.NavigationController?.TopViewController==shelf && shelf.TabBarController?.SelectedViewController==shelf.NavigationController)
                shelf.Notice(summary,string.Join("\n",failed.Select(x=>$"《{x.Entry.Title}》{x.Problem}")));
            else UI.Report(summary,queue:true);
        }
    }
}
