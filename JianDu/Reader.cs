using Foundation;
using UIKit;
using AVFoundation;
using ReadBox;
using static State;

partial class Reader : UITableViewController
{
    readonly Book book;
    readonly UIBarButtonItem play;
    readonly List<NSObject> observers=[];
    readonly HashSet<(int Chapter,int Row)> marked=[];
    CancellationTokenSource? loading;
    int? requestedChapter;
    int StepOrigin=>requestedChapter ?? (speaking ? AudioPlayer.Shared.ChapterTarget : chapter);
    NSTimer? focusCommit,chapterAnnounce;
    int chapter,row;
    long started;
    long openedAt;
    bool active,commitReadingPosition,needsForegroundReveal;
    bool reflowing;
    double priorWidth,lastReadingY;
    readonly UIBarButtonItem previous,next,more;
    internal string BookId => book.Id;
    string[] Lines=>book.Chapters[chapter].Paragraphs;
    bool Paged=>Screens.Option("mode",2)==1 && !UI.Large && !UIAccessibility.IsSwitchControlRunning;
    void Arrange()
    {
        playButton.SetCompact(UI.Large || TableView.Bounds.Width<390);
        if(ToolbarItems is {Length:>0}) return;
        UIBarButtonItem Gap()=>new(UIBarButtonSystemItem.FlexibleSpace);
        ToolbarItems=[previous,Gap(),play,Gap(),distance,Gap(),next,Gap(),more];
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
                Reveal(!speaking);
            } finally {reflowing=false;}
        });
    }

    public Reader(Book book,int chapter,int row) : base(UITableViewStyle.Grouped)
    {
        this.book=book;
        this.chapter=chapter;
        this.row=Math.Clamp(row,0,Lines.Length-1);
        HidesBottomBarWhenPushed=true;
        SetupButtons();
        play=new(playButton);
        distance=new(distanceButton);
        NavigationItem.RightBarButtonItem=new UIBarButtonItem("目录",UIBarButtonItemStyle.Plain,(_,_)=>this.Push(Screens.Contents(book,Choose,chapter)));
        NavigationItem.BackButtonTitle="正文";
        UIBarButtonItem Tool(string symbol,string label,Action run)=>new(UIImage.GetSystemImage(symbol)!,
            UIBarButtonItemStyle.Plain,(_,_)=>run()){AccessibilityLabel=label,Width=44};
        previous=Tool("backward.end","上一章",()=>StepChapter(-1));
        next=Tool("forward.end","下一章",()=>StepChapter(1));
        // Standard expandable pull-up toolbar button (UIMenu pops up from the bottom-right control).
        more=new UIBarButtonItem(UIImage.GetSystemImage("ellipsis.circle")!,BuildMoreMenu()) {
            AccessibilityLabel="更多",
            Width=44,
            AccessibilityHint="展开搜索、章节导航、书签、阅读和听书设置",
            AccessibilityIdentifier="reader.more"
        };
        previous.AccessibilityIdentifier="reader.previous";
        next.AccessibilityIdentifier="reader.next";
        SyncChapterButtons();
    }
    void SyncChapterButtons()
    {
        int current=StepOrigin;
        previous.Enabled=current>0;
        next.Enabled=current+1<book.Chapters.Length;
    }
    void StepChapter(int delta)
    {
        Change(StepOrigin+delta,0,focusContent:false);
    }
    void Choose(Page p,int c,int r)
    {
        if (c<0 || c>=book.Chapters.Length) return;
        p.Work("正在打开章节",async ct=>{
            await Screens.EnsureChapter(book,c,ct);
            ct.ThrowIfCancellationRequested();
            if(p.NavigationController is not {} nav || nav.TopViewController!=p || NavigationController!=nav) return;
            needsForegroundReveal=false;
            chapter=c;row=Math.Clamp(r,0,Lines.Length-1);offset=0;
            AudioPlayer.Shared.SelectLocation(book,chapter,row);
            nav.PopToViewController(this,UI.Animate);
        });
    }
    UIToolbarAppearance? savedToolbarStyle,savedToolbarEdge;
    BookTheme.Palette CurrentPalette => BookTheme.ForOption(Screens.Option("paper",4));
    public override void ViewWillAppear(bool animated)
    {
        base.ViewWillAppear(animated);
        if(lifetime.IsCancellationRequested) {lifetime.Dispose();lifetime=new();}
        NavigationController?.SetToolbarHidden(false,false);
        var palette=CurrentPalette;
        OverrideUserInterfaceStyle=palette.InterfaceStyle;
        View!.BackgroundColor=palette.Background;
        TableView.BackgroundColor=palette.Background;
        TableView.SeparatorStyle=UITableViewCellSeparatorStyle.None;
        NavigationItem.LargeTitleDisplayMode=UINavigationItemLargeTitleDisplayMode.Never;
        bool warmPaper=Screens.Option("paper",4)==3;
        if(warmPaper) {
            var navAppearance=new UINavigationBarAppearance();
            navAppearance.ConfigureWithDefaultBackground();
            navAppearance.BackgroundColor=palette.Background.ColorWithAlpha(0.94f);
            navAppearance.TitleTextAttributes=new UIStringAttributes {ForegroundColor=palette.Ink};
            NavigationItem.StandardAppearance=navAppearance;
            NavigationItem.ScrollEdgeAppearance=navAppearance;
        } else {
            NavigationItem.StandardAppearance=null;
            NavigationItem.ScrollEdgeAppearance=null;
        }
        if(NavigationController?.Toolbar is {} bar) {
            savedToolbarStyle=bar.StandardAppearance;
            savedToolbarEdge=bar.ScrollEdgeAppearance;
            var appearance=new UIToolbarAppearance();
            appearance.ConfigureWithDefaultBackground();
            if(warmPaper) appearance.BackgroundColor=palette.Background.ColorWithAlpha(0.94f);
            bar.StandardAppearance=appearance;
            bar.ScrollEdgeAppearance=appearance;
        }
        UI.Layout(TableView);
        TableView.AccessibilityIdentifier="reader.paragraphs";
        Arrange();
        TableView.RowHeight=UITableView.AutomaticDimension;
        TableView.PagingEnabled=false;
        UpdatePage();
        SyncChapterButtons();
    }
    void UpdatePage()
    {
        Title=book.Title;
        marked.Clear();
        foreach(var m in Db.Marks(book.Id)) marked.Add((m.Chapter,m.Row));
        ready.Clear();
        for(int i=0;i<book.Chapters.Length;i++) if(book.Chapters[i].Paragraphs.Length>0) ready.Add(i);
        TableView.ReloadData();
    }
    public override bool AccessibilityPerformMagicTap()=>PerformMagicTap();
    internal bool PerformMagicTap()
    {
        if(!active || PresentedViewController!=null) return false;
        Toggle();
        return true;
    }
    public override void ViewDidAppear(bool animated)
    {
        base.ViewDidAppear(animated);
        active=true;
        if(NavigationController?.InteractivePopGestureRecognizer is {} back)
            swipeRight?.RequireGestureRecognizerToFail(back);
        bool resumedAudio=AttachAudio();
        State.MagicTap=PerformMagicTap;
        UpdateReadingClock();
        if(openedAt==0) {
            openedAt=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Db.MarkOpened(book.Id,openedAt);
        }
        Save(row,true);
        Reveal(!IsPlayingThisBook,focusParagraph:resumedAudio);
        lastReadingY=TableView.ContentOffset.Y;
        Nearby(chapter);
        var nc=NSNotificationCenter.DefaultCenter;
        observers.Add(UIApplication.Notifications.ObserveContentSizeCategoryChanged((_,_)=>Reflow()));
        observers.Add(nc.AddObserver(UIView.SwitchControlStatusDidChangeNotification,_=>Reflow()));
        observers.Add(nc.AddObserver(UIView.VoiceOverStatusDidChangeNotification,_=>Reflow()));
        observers.Add(nc.AddObserver(UIView.ElementFocusedNotification,n=>{
            if(reflowing || speaking || needsForegroundReveal || loading!=null || !active ||
                UIApplication.SharedApplication.ApplicationState!=UIApplicationState.Active) return;
            var item=n.UserInfo?[UIView.FocusedElementKey];
            if(item is UITableViewCell cell && TableView.IndexPathForCell(cell) is {} path)
                ScheduleFocus(path.Section,path.Row);
            else if(item is UITableViewHeaderFooterView header && header.AccessibilityIdentifier=="reader.chapterTitle")
                ScheduleFocus((int)header.Tag,0);
            else
                CancelPendingFocus();
        }));
        observers.Add(UIApplication.Notifications.ObserveWillResignActive((_,_)=> {
            RecordTime();
            CancelPendingFocus();
            userDragging=false;
            if(speaking) needsForegroundReveal=true;
        }));
        observers.Add(UIApplication.Notifications.ObserveDidBecomeActive((_,_)=>{
            UpdateReadingClock();
            SyncFromAudioOnForeground();
        }));
    }
    public override void ViewWillDisappear(bool animated)
    {
        active=false;
        userDragging=false;
        if(NavigationController?.Toolbar is {} bar && savedToolbarStyle!=null) {
            bar.StandardAppearance=savedToolbarStyle;
            bar.ScrollEdgeAppearance=savedToolbarEdge;
            savedToolbarStyle=savedToolbarEdge=null;
        }
        if(speaking) needsForegroundReveal=true;
        if(commitReadingPosition && !speaking && !needsForegroundReveal) {
            Save(row,true);
            if(Math.Abs(TableView.ContentOffset.Y-lastReadingY)>1) Db.RecordHistory(book,chapter,row,openedAt);
        }
        commitReadingPosition=false;
        State.MagicTap=null;
        DetachAudio();
        CancelPendingFocus();
        CancelChapterAnnounce();
        loading?.Cancel();
        lifetime.Cancel();
        // Keep background playback running after leaving the reader; controlled via the bottom mini player.
        RecordTime();
        foreach(var obs in observers) {NSNotificationCenter.DefaultCenter.RemoveObserver(obs);obs.Dispose();}
        observers.Clear();
        base.ViewWillDisappear(animated);
    }
    void CancelPendingFocus()
    {
        focusCommit?.Invalidate();focusCommit?.Dispose();focusCommit=null;
    }
    void CancelChapterAnnounce()
    {
        chapterAnnounce?.Invalidate();chapterAnnounce?.Dispose();chapterAnnounce=null;
    }
    // Announce chapter switches on a fresh run-loop turn after UIKit finishes ScrollToRow / bar button updates
    // without moving VoiceOver focus away from the chapter buttons.
    void AnnounceChapterSwitch(int targetChapter)
    {
        CancelChapterAnnounce();
        chapterAnnounce=NSTimer.CreateScheduledTimer(TimeSpan.FromMilliseconds(45),_=>{
            chapterAnnounce=null;
            if(!active || IsPlayingThisBook || chapter!=targetChapter) return;
            string title=book.Chapters[chapter].Title;
            if(chapter==0) title+="，已是第一章";
            else if(chapter+1==book.Chapters.Length) title+="，已是最后一章";
            UI.Say(title,queue:true);
        });
    }
    // Debounce VoiceOver paragraph focus so brushing cells on the way to the Play toolbar never skips opening lines.
    void ScheduleFocus(int targetChapter,int targetRow)
    {
        CancelPendingFocus();
        focusCommit=NSTimer.CreateScheduledTimer(TimeSpan.FromMilliseconds(800),_=>{
            focusCommit=null;
            if(active && !needsForegroundReveal && loading==null && !reflowing &&
                UIApplication.SharedApplication.ApplicationState==UIApplicationState.Active) {
                // Focus alone must not write history or change a paused audio session.
                if(!speaking && ready.Contains(targetChapter) && (chapter!=targetChapter || row!=targetRow)) {
                    chapter=targetChapter;
                    SyncChapterButtons();
                    row=targetRow;
                    commitReadingPosition=true;
                    offset=0;
                }
            }
        });
    }
    void UpdateReadingClock()
    {
        if(!active || IsPlayingThisBook || UIApplication.SharedApplication.ApplicationState!=UIApplicationState.Active)
            RecordTime();
        else if(started==0) started=Environment.TickCount64;
    }
    void RecordTime()
    {
        if (started!=0) Db.Count(book.Id,(Environment.TickCount64-started)/1000);
        started=0;
    }
    void Save(int n,bool force=false)
    {
        if (n<0 || n>=Lines.Length || (n==row && !force)) return;
        if(n!=row) offset=0;
        row=n; Db.Move(book.Id,chapter,n);
    }
    double dragStart;
    bool userDragging;
    [Export("scrollViewWillBeginDragging:")]
    public void BeginDrag(UIScrollView view)
    {
        dragStart=view.ContentOffset.Y;
        userDragging=active && !needsForegroundReveal && !IsPlayingThisBook;
    }
    [Export("scrollViewWillEndDragging:withVelocity:targetContentOffset:")]
    public void EndDrag(UIScrollView view,CoreGraphics.CGPoint velocity,ref CoreGraphics.CGPoint target)
    {
        if(!Paged || UIAccessibility.IsVoiceOverRunning || speaking) return;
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
        if(!userDragging) return;
        userDragging=false;
        if(active && !needsForegroundReveal && !IsPlayingThisBook && !UIAccessibility.IsVoiceOverRunning &&
            UIApplication.SharedApplication.ApplicationState==UIApplicationState.Active &&
            Math.Abs(TableView.ContentOffset.Y-dragStart)>1 &&
            TableView.IndexPathsForVisibleRows is {Length:>0} paths) {
            var first=paths.OrderBy(p=>p.Section).ThenBy(p=>p.Row).First();
            SelectPosition(first.Section,first.Row);
            Db.RecordHistory(book,chapter,row,openedAt);
        }
    }

    sealed class ChapterHeaderView : UITableViewHeaderFooterView
    {
        readonly UILabel eyebrow=new() {
            Font=UIFont.PreferredCaption1 ?? UI.BodyFont,
            Lines=1,
            AdjustsFontForContentSizeCategory=true,
            IsAccessibilityElement=false,
            TranslatesAutoresizingMaskIntoConstraints=false
        };
        readonly UILabel label=new() {
            Lines=0,
            LineBreakMode=UILineBreakMode.WordWrap,
            AdjustsFontForContentSizeCategory=true,
            IsAccessibilityElement=false,
            TranslatesAutoresizingMaskIntoConstraints=false
        };
        readonly UIView rule=new() {
            IsAccessibilityElement=false,
            TranslatesAutoresizingMaskIntoConstraints=false
        };
        public ChapterHeaderView(NSString reuse) : base(reuse)
        {
            IsAccessibilityElement=true;
            AccessibilityTraits=UIAccessibilityTrait.Header;
            AccessibilityIdentifier="reader.chapterTitle";
            ContentView.IsAccessibilityElement=false;
            ContentView.AccessibilityElementsHidden=true;
            ContentView.AddSubview(eyebrow);
            ContentView.AddSubview(label);
            ContentView.AddSubview(rule);
            var g=ContentView.LayoutMarginsGuide;
            NSLayoutConstraint.ActivateConstraints([
                eyebrow.LeadingAnchor.ConstraintEqualTo(g.LeadingAnchor),
                eyebrow.TrailingAnchor.ConstraintEqualTo(g.TrailingAnchor),
                eyebrow.TopAnchor.ConstraintEqualTo(ContentView.TopAnchor,26),
                label.LeadingAnchor.ConstraintEqualTo(g.LeadingAnchor),
                label.TrailingAnchor.ConstraintEqualTo(g.TrailingAnchor),
                label.TopAnchor.ConstraintEqualTo(eyebrow.BottomAnchor,4),
                rule.LeadingAnchor.ConstraintEqualTo(g.LeadingAnchor),
                rule.WidthAnchor.ConstraintEqualTo(44),
                rule.HeightAnchor.ConstraintEqualTo(2),
                rule.TopAnchor.ConstraintEqualTo(label.BottomAnchor,12),
                rule.BottomAnchor.ConstraintEqualTo(ContentView.BottomAnchor,-12)
            ]);
            rule.Layer.CornerRadius=1;
        }
        public void Configure(string title,nint section,int total,BookTheme.Palette palette)
        {
            Tag=section;
            var headingFont=UIFont.PreferredTitle2 ?? UI.BodyFont;
            if(headingFont.FontDescriptor.CreateWithTraits(UIFontDescriptorSymbolicTraits.Bold) is {} bold &&
                UIFont.FromDescriptor(bold,0) is {} weighted)
                headingFont=weighted;
            eyebrow.Text=$"第 {(int)section+1} / {total} 章";
            eyebrow.TextColor=palette.Muted;
            label.Font=headingFont;
            label.Text=title;
            label.TextColor=palette.Ink;
            rule.BackgroundColor=palette.Rule;
            IsAccessibilityElement=true;
            AccessibilityTraits=UIAccessibilityTrait.Header;
            AccessibilityLabel=title;
            AccessibilityIdentifier="reader.chapterTitle";
            ContentView.IsAccessibilityElement=false;
            ContentView.AccessibilityElementsHidden=true;
        }
        public override void PrepareForReuse()
        {
            base.PrepareForReuse();
            Tag=-1;
            eyebrow.Text=null;
            label.Text=null;
            AccessibilityLabel=null;
            IsAccessibilityElement=true;
            AccessibilityTraits=UIAccessibilityTrait.Header;
            ContentView.IsAccessibilityElement=false;
            ContentView.AccessibilityElementsHidden=true;
        }
    }
    public override UIView GetViewForHeader(UITableView table,nint section)
    {
        var header=table.DequeueReusableHeaderFooterView("chapter") as ChapterHeaderView
            ?? new ChapterHeaderView(new NSString("chapter"));
        header.Configure(book.Chapters[section].Title,section,book.Chapters.Length,CurrentPalette);
        return header;
    }
    public override UITableViewCell GetCell(UITableView table,NSIndexPath path)
    {
        int n=path.Row,c=path.Section;
        var palette=CurrentPalette;
        if(!ready.Contains(c)) {
            var stub=table.DequeueReusableCell("load")??new UITableViewCell(UITableViewCellStyle.Default,"load");
            string label=failed.Contains(c)?"加载失败，轻点重试":"正在加载章节";
            var sc=UI.Text(label);
            sc.TextProperties.Color=palette.Muted;
            stub.ContentConfiguration=sc;
            stub.BackgroundConfiguration=UIBackgroundConfiguration.ClearConfiguration;
            stub.IsAccessibilityElement=true;
            stub.AccessibilityLabel=label;
            stub.AccessibilityTraits=UIAccessibilityTrait.Button;
            return stub;
        }
        var cell=table.DequeueReusableCell("paragraph")??new UITableViewCell(UITableViewCellStyle.Default,"paragraph");
        var text=book.Chapters[c].Paragraphs[n];
        var font=Screens.Option("font",3) switch {
            1=>UIFont.PreferredTitle3 ?? UI.BodyFont,2=>UIFont.PreferredTitle2 ?? UI.BodyFont,_=>UI.BodyFont
        };
        var style=new NSMutableParagraphStyle {LineHeightMultiple=1.48f,LineBreakMode=UILineBreakMode.WordWrap};
        var content=UI.Text(text);
        content.AttributedText=new NSAttributedString(text,new UIStringAttributes {
            Font=font,ForegroundColor=palette.Ink,ParagraphStyle=style
        });
        content.DirectionalLayoutMargins=new NSDirectionalEdgeInsets(11,UI.Large?12:22,11,UI.Large?12:22);
        cell.ContentConfiguration=content;
        cell.BackgroundConfiguration=UIBackgroundConfiguration.ClearConfiguration;
        cell.PreservesSuperviewLayoutMargins=true;
        cell.IsAccessibilityElement=true;
        cell.AccessibilityIdentifier=$"reader.chapter.{c}.paragraph.{n}";
        cell.AccessibilityTraits=UIAccessibilityTrait.StaticText;
        cell.AccessibilityLabel=text;
        cell.AccessibilityHint=null;
        Configure(cell,c,n);
        return cell;
    }
    void Configure(UITableViewCell cell,int c,int n)
    {
        bool saved=marked.Contains((c,n));
        if(saved) {
            if(cell.AccessoryView is not UIImageView) {
                var mark=new UIImageView(UIImage.GetSystemImage("bookmark.fill")) {
                    TintColor=UIColor.SystemBlue,IsAccessibilityElement=false
                };
                mark.SizeToFit();
                cell.AccessoryView=mark;
            }
        } else {
            cell.AccessoryView=null;
        }
        cell.Accessory=UITableViewCellAccessory.None;
        cell.AccessibilityValue=saved?"已加书签":null;
        cell.AccessibilityCustomActions=null;
    }
    void Bookmark(int c,int n)
    {
        var line=book.Chapters[c].Paragraphs[n];
        int len=Math.Min(40,line.Length);
        if (len<line.Length && char.IsLowSurrogate(line[len])) len--;
        var mark=new Mark(c,n,line[..len]);
        if(marked.Contains((c,n))){Db.Remove(book.Id,mark);marked.Remove((c,n));}
        else {Db.Add(book.Id,mark);marked.Add((c,n));}
        if(TableView.CellAt(NSIndexPath.FromRowSection(n,c)) is {} cell) Configure(cell,c,n);
        UI.Say(marked.Contains((c,n))?"已添加书签":"已删除书签");
    }
    public override void RowSelected(UITableView table,NSIndexPath path)
    {
        table.DeselectRow(path,false);
        if(IsPlayingThisBook) Pause();
        int n=path.Row,c=path.Section;
        if(!ready.Contains(c)) {Change(c,0);return;}
        SelectPosition(c,n,true);
        Db.RecordHistory(book,chapter,row,openedAt);
        var alert=UIAlertController.Create($"第 {n+1} 段",null,UIAlertControllerStyle.Alert);
        alert.AddAction(UIAlertAction.Create(marked.Contains((c,n))?"删除书签":"添加书签",UIAlertActionStyle.Default,_=>Bookmark(c,n)));
        alert.AddAction(UIAlertAction.Create("从本段朗读",UIAlertActionStyle.Default,_=>Start(n)));
        alert.AddAction(UIAlertAction.Create("取消",UIAlertActionStyle.Cancel,null));
        PresentViewController(alert,UI.Animate,null);
    }
    void OpenBookSearch()
    {
        if(!active || PresentedViewController!=null) return;
        PresentViewController(BookSearchSheet.Create(book,JumpToSearchMatch),UI.Animate,null);
    }
    async void JumpToSearchMatch(int targetChapter,int targetRow,int targetOffset)
    {
        if(!active || targetChapter<0 || targetChapter>=book.Chapters.Length) return;
        CancelPendingFocus();
        CancelChapterAnnounce();
        bool wasPlaying=IsPlayingThisBook;
        if(wasPlaying) Pause();
        if(loading is {} prev) { loading=null; requestedChapter=null; NavigationItem.Prompt=null; prev.Cancel(); }
        using var task=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        loading=task;
        try {
            await LoadSection(targetChapter,task.Token);
            if(!active || task.IsCancellationRequested || loading!=task) return;
            int clampedRow=Math.Clamp(targetRow,0,Math.Max(0,book.Chapters[targetChapter].Paragraphs.Length-1));
            SelectPosition(targetChapter,clampedRow,true);
            offset=Math.Clamp(targetOffset,0,Math.Max(0,Lines[row].Length-1));
            AudioPlayer.Shared.SelectLocation(book,chapter,row,offset);
            Db.RecordHistory(book,chapter,row,openedAt);
            SyncChapterButtons();
            Reveal(true,focusParagraph:true);
            UI.Haptic();
        } catch(OperationCanceledException) {}
        catch(Exception ex) {
            if(active && loading==task) this.Notice("无法跳转到搜索位置",ex.Message);
        } finally { if(loading==task) loading=null; }
    }
    UIMenu BuildMoreMenu()=>UIMenu.Create("",[UIDeferredMenuElement.CreateUncached(completion=>completion(BuildMoreActions()))]);
    UIMenuElement[] BuildMoreActions()
    {
        int selected=row;
        var items=new List<UIMenuElement>();
        UIAction Item(string title,string symbol,Action run,bool destructive=false) {
            var act=UIAction.Create(title,UIImage.GetSystemImage(symbol),null,_=>BeginInvokeOnMainThread(run));
            if(destructive) act.Attributes=UIMenuElementAttributes.Destructive;
            return act;
        }
        items.Add(Item("搜索","magnifyingglass",OpenBookSearch));
        if(StepOrigin>0) items.Add(Item("上一章","backward.end",()=>StepChapter(-1)));
        if(StepOrigin+1<book.Chapters.Length) items.Add(Item("下一章","forward.end",()=>StepChapter(1)));
        items.Add(Item("跳到指定段落","number",()=>this.Input("跳到指定段落",$"请输入 1 到 {Lines.Length} 之间的段落编号",(selected+1).ToString(),text=>{
            if(!int.TryParse(text,out int target) || target<1 || target>Lines.Length) {
                this.Notice("段落编号超出范围",$"可输入 1 到 {Lines.Length}"); return;
            }
            if(IsPlayingThisBook) Pause();
            SelectPosition(chapter,target-1,true);
            AudioPlayer.Shared.SyncPosition(book,chapter,row,0);
            Db.RecordHistory(book,chapter,row,openedAt);
            Reveal(true);
        })));
        items.Add(Item("查看书签","bookmark",()=>this.Push(Screens.Marks(book,Choose))));
        items.Add(Item(marked.Contains((chapter,selected))?"删除当前书签":"添加当前书签",
            marked.Contains((chapter,selected))?"bookmark.slash":"bookmark.fill",()=>Bookmark(chapter,selected)));
        items.Add(Item("阅读与听书设置","textformat.size",()=>this.Push(Screens.Preferences())));
        if(speaking) items.Add(Item("停止朗读","stop.circle",Stop,destructive:true));
        return items.ToArray();
    }
    async void Change(int c,int n,bool listening=false,bool focusContent=true)
    {
        if(!active) return;
        CancelPendingFocus();
        CancelChapterAnnounce();
        if(c<0 || c>=book.Chapters.Length) {
            UI.Say(c<0?"已是第一章":"已是最后一章");
            return;
        }
        if(loading is {} prevLoad) {
            loading=null;
            requestedChapter=null;
            NavigationItem.Prompt=null;
            prevLoad.Cancel();
        }
        if(IsPlayingThisBook || listening) {
            AudioPlayer.Shared.JumpChapter(c,listening:true);
            SyncChapterButtons();
            return;
        }
        using var task=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        loading=task;
        requestedChapter=c;
        SyncChapterButtons();
        try {
            if (book.Source!="" && book.Chapters[c].Paragraphs.Length==0) {NavigationItem.Prompt="正在加载章节";UI.Say("正在加载章节");}
            await LoadSection(c,task.Token);
            if(!active || task.IsCancellationRequested || loading!=task) return;
            SelectPosition(c,n,true);
            AudioPlayer.Shared.SelectLocation(book,chapter,row);
            Db.RecordHistory(book,chapter,row,openedAt);
            SyncChapterButtons();
            // Keep VoiceOver focus on toolbar Next/Previous buttons when triggered from toolbar.
            Reveal(focusContent,alignTop:true);
            if(!focusContent) {
                UI.Haptic();
                AnnounceChapterSwitch(chapter);
            }
        } catch(OperationCanceledException) {
            if(active && loading==task) UI.Say("加载章节超时，请重试");
        } catch(Exception ex) {
            if(active && loading==task) this.Notice("未能切换章节",ex.Message);
        } finally {
            if(loading==task) {
                loading=null;
                requestedChapter=null;
                NavigationItem.Prompt=null;
                SyncChapterButtons();
            }
        }
    }
    public override UIKeyCommand[] KeyCommands => [
        UIKeyCommand.Create(new NSString("b"),UIKeyModifierFlags.Command,new ObjCRuntime.Selector("readBoxBookmark:")),
        UIKeyCommand.Create(new NSString("r"),UIKeyModifierFlags.Command,new ObjCRuntime.Selector("readBoxSpeech:")),
        UIKeyCommand.Create(UIKeyCommand.LeftArrow,UIKeyModifierFlags.Command,new ObjCRuntime.Selector("readBoxPrevious:")),
        UIKeyCommand.Create(UIKeyCommand.RightArrow,UIKeyModifierFlags.Command,new ObjCRuntime.Selector("readBoxNext:"))
    ];
    [Export("readBoxBookmark:")] public void KeyboardBookmark(UIKeyCommand cmd)=>Bookmark(chapter,row);
    [Export("readBoxSpeech:")] public void KeyboardSpeech(UIKeyCommand cmd)=>Toggle();
    [Export("readBoxPrevious:")] public void KeyboardPrevious(UIKeyCommand cmd)=>StepChapter(-1);
    [Export("readBoxNext:")] public void KeyboardNext(UIKeyCommand cmd)=>StepChapter(1);
}