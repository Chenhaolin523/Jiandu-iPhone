using Foundation;
using UIKit;
using AVFoundation;
using ReadBox;
using static State;

partial class Reader : UITableViewController
{
    Book book;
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
    UIFont? readingFont;
    UIAccessibilityCustomRotor? bookmarkRotor;
    internal string BookId => book.Id;
    string[] Lines=>book.Chapters[chapter].Paragraphs;
    bool Paged=>Screens.Option("mode",2)==1 && !UI.Large && !UIAccessibility.IsSwitchControlRunning;
    void Arrange()
    {
        // Six controls share the bar. The label returns when there is room for it.
        playButton.SetCompact(UI.Large || TableView.Bounds.Width<430);
        if(ToolbarItems is {Length:>0}) return;
        UIBarButtonItem Gap()=>new(UIBarButtonSystemItem.FlexibleSpace);
        ToolbarItems=[previous,Gap(),rewind,Gap(),play,Gap(),fastForward,Gap(),next,Gap(),more];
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
                readingFont=null;
                TableView.ReloadData();
                Reveal(!speaking);
            } finally {reflowing=false;}
        });
    }

    public Reader(Book book,int chapter,int row,int startAt=0) : base(UITableViewStyle.Grouped)
    {
        this.book=book;
        this.chapter=chapter;
        this.row=Math.Clamp(row,0,Lines.Length-1);
        offset=Math.Clamp(startAt,0,Math.Max(0,Lines[this.row].Length-1));
        HidesBottomBarWhenPushed=true;
        SetupButtons();
        play=new(playButton);
        rewind=new(backButton);
        fastForward=new(forwardButton);
        NavigationItem.RightBarButtonItem=new UIBarButtonItem("目录",UIBarButtonItemStyle.Plain,(_,_)=>this.Push(Screens.Contents(this.book,(p,c,r)=>Choose(p,new(c,r),JumpKind.Contents),this.chapter)));
        NavigationItem.BackButtonTitle="正文";
        UIBarButtonItem Tool(string symbol,string label,Action run)=>new(UIImage.GetSystemImage(symbol)!,
            UIBarButtonItemStyle.Plain,(_,_)=>run()){AccessibilityLabel=label,Width=44};
        previous=Tool("backward.end","上一章",()=>StepChapter(-1));
        next=Tool("forward.end","下一章",()=>StepChapter(1));
        // Standard expandable pull-up toolbar button (UIMenu pops up from the bottom-right control).
        more=new UIBarButtonItem(UIImage.GetSystemImage("ellipsis.circle")!,BuildMoreMenu()) {
            AccessibilityLabel="更多",
            Width=44,
            AccessibilityHint="显示搜索、跳转历史、书签、章节、定时和设置",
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
    // The place being read or heard right now.
    Cursor Here=>speaking?new(AudioPlayer.Shared.Chapter,AudioPlayer.Shared.Row,AudioPlayer.Shared.Offset):new(chapter,row,offset);
    // Used by pages on top of the reader. Without a kind the destination already has its own record.
    internal void Choose(Page p,Cursor to,JumpKind? kind)
    {
        int c=to.Chapter;
        if (c<0 || c>=book.Chapters.Length) return;
        p.Work("正在打开章节",async ct=>{
            await Screens.EnsureChapter(book,c,ct);
            ct.ThrowIfCancellationRequested();
            if(p.NavigationController is not {} nav || nav.TopViewController!=p || NavigationController!=nav) return;
            var from=Here;
            needsForegroundReveal=false;
            chapter=c;row=Math.Clamp(to.Row,0,Lines.Length-1);offset=Math.Clamp(to.Offset,0,Math.Max(0,Lines[row].Length-1));
            Screens.RecordJump(book,from,new(chapter,row,offset),kind);
            AudioPlayer.Shared.SelectLocation(book,chapter,row,offset);
            nav.PopToViewController(this,UI.Animate);
        });
    }
    UIToolbarAppearance? savedToolbarStyle,savedToolbarEdge;
    BookTheme.Palette CurrentPalette => BookTheme.ForOption(Screens.Option("paper",4));
    public override void ViewWillAppear(bool animated)
    {
        base.ViewWillAppear(animated);
        if(book.Source!="" && Db.FindEntry(book.Id) is {} saved && saved.Count>book.Chapters.Length)
            book=Offline.Extended(book,Db.Open(book.Id,false));
        if(lifetime.IsCancellationRequested) {lifetime.Dispose();lifetime=new();}
        NavigationController?.SetToolbarHidden(false,false);
        var palette=CurrentPalette;
        OverrideUserInterfaceStyle=palette.InterfaceStyle;
        // The bars belong to the navigation controller. Without this a dark page keeps light bars, and the other way round.
        if(NavigationController is {} container) container.OverrideUserInterfaceStyle=palette.InterfaceStyle;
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
        if(Screens.Option("bookmarkRotor",2)==1) EnableBookmarkRotor();
    }
    // Opt in so ordinary reading does not introduce a custom rotor prompt.
    void EnableBookmarkRotor()
    {
        bookmarkRotor??=new UIAccessibilityCustomRotor("本章书签",predicate=>{
            int origin=row,c=chapter;
            if(predicate.CurrentItem?.TargetElement is UITableViewCell cell && TableView.IndexPathForCell(cell) is {} at) {origin=at.Row;c=at.Section;}
            var rows=marked.Where(m=>m.Chapter==c).Select(m=>m.Row);
            int i=predicate.SearchDirection==UIAccessibilityCustomRotorDirection.Next
                ?rows.Where(n=>n>origin).DefaultIfEmpty(-1).Min()
                :rows.Where(n=>n<origin).DefaultIfEmpty(-1).Max();
            if(i<0 || i>=book.Chapters[c].Paragraphs.Length) return null;
            var path=NSIndexPath.FromRowSection(i,c);
            TableView.ScrollToRow(path,UITableViewScrollPosition.Top,false);
            TableView.LayoutIfNeeded();
            return TableView.CellAt(path) is {} target ? new UIAccessibilityCustomRotorItemResult(target,null) : null;
        });
        TableView.SetAccessibilityCustomRotors([bookmarkRotor]);
    }
    void UpdatePage()
    {
        Title=book.Title;
        readingFont=null;
        spoken=null;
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
            Persist(db=>db.MarkOpened(book.Id,openedAt));
        }
        SavePlace();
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
            // VoiceOver and Switch Control move the place without scrolling by hand. The app may never return from here.
            if(commitReadingPosition && !speaking && !needsForegroundReveal) Save(row,true);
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
        if(NavigationController is {} container) container.OverrideUserInterfaceStyle=UIUserInterfaceStyle.Unspecified;
        if(IsMovingFromParentViewController) {
            var left=Here;
            string sentence=Screens.Quote(book,left);
            Persist(db=>db.AddJump(book.Id,JumpKind.Left,left,sentence));
        }
        if(speaking) needsForegroundReveal=true;
        if(commitReadingPosition && !speaking && !needsForegroundReveal) {
            Save(row,true);
            if(Math.Abs(TableView.ContentOffset.Y-lastReadingY)>1) Persist(db=>db.RecordHistory(book,chapter,row,openedAt));
        }
        commitReadingPosition=false;
        State.MagicTap=null;
        DetachAudio();
        if(bookmarkRotor!=null) {
            TableView.SetAccessibilityCustomRotors([]);
            bookmarkRotor=null;
        }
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
        if (started!=0) Persist(db=>db.Count(book.Id,(Environment.TickCount64-started)/1000));
        started=0;
    }
    void Save(int n,bool force=false)
    {
        if (n<0 || n>=Lines.Length || (n==row && !force)) return;
        if(n!=row) offset=0;
        row=n; Persist(db=>db.Move(book.Id,chapter,n));
    }
    // Opening a book is not progress. If it were saved, this device would win over newer reading elsewhere at the next sync.
    void SavePlace()
    {
        if(Db.ShelfPosition(book.Id) is not {} saved || saved.Chapter!=chapter || saved.Row!=row) Save(row,true);
    }
    double dragStart;
    bool userDragging;
    [Export("scrollViewWillBeginDragging:")]
    public void BeginDrag(UIScrollView view)
    {
        dragStart=view.ContentOffset.Y;
        turning=false;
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
            Persist(db=>db.RecordHistory(book,chapter,row,openedAt));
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
            eyebrow.Text=$"第 {(int)section+1} / {total} 章";
            eyebrow.TextColor=palette.Muted;
            label.Font=UI.Bold(UIFont.PreferredTitle1);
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
            bool retry=failed.Contains(c);
            string label=retry?"加载失败，重新加载":"正在加载章节";
            var sc=UI.Text(label);
            sc.TextProperties.Color=palette.Muted;
            stub.ContentConfiguration=sc;
            stub.BackgroundConfiguration=UIBackgroundConfiguration.ClearConfiguration;
            stub.IsAccessibilityElement=true;
            stub.AccessibilityLabel=label;
            stub.AccessibilityTraits=retry?UIAccessibilityTrait.Button:UIAccessibilityTrait.StaticText|UIAccessibilityTrait.UpdatesFrequently;
            return stub;
        }
        var cell=table.DequeueReusableCell("paragraph")??new UITableViewCell(UITableViewCellStyle.Default,"paragraph");
        var text=book.Chapters[c].Paragraphs[n];
        cell.ContentConfiguration=ParagraphContent(c,n);
        cell.BackgroundConfiguration=UIBackgroundConfiguration.ClearConfiguration;
        cell.PreservesSuperviewLayoutMargins=true;
        cell.IsAccessibilityElement=true;
        cell.AccessibilityIdentifier=$"reader.chapter.{c}.paragraph.{n}";
        cell.AccessibilityTraits=UIAccessibilityTrait.StaticText;
        cell.AccessibilityLabel=text;
        cell.AccessibilityHint=null;
        cell.SetResponds(true);
        Configure(cell,c,n);
        return cell;
    }
    UIListContentConfiguration ParagraphContent(int c,int n)
    {
        var palette=CurrentPalette;
        var text=book.Chapters[c].Paragraphs[n];
        var styled=new NSMutableAttributedString(text,new UIStringAttributes {
            Font=readingFont??=Screens.ReadingFont(),ForegroundColor=palette.Ink,
            ParagraphStyle=new NSMutableParagraphStyle {LineHeightMultiple=Screens.LineSpacing,LineBreakMode=UILineBreakMode.WordWrap}
        });
        if(spoken is {} now && now.Chapter==c && now.Row==n && now.End>now.Start && now.End<=text.Length)
            styled.AddAttributes(new UIStringAttributes {ForegroundColor=palette.Ink,BackgroundColor=palette.Spoken},
                new NSRange(now.Start,now.End-now.Start));
        var content=UI.Text(text);
        content.AttributedText=styled;
        // The font already follows Dynamic Type and the reader's own scale. Reflow rebuilds it when either changes.
        content.TextProperties.AdjustsFontForContentSizeCategory=false;
        int side=UI.Large?12:22;
        content.DirectionalLayoutMargins=new NSDirectionalEdgeInsets(11,side,11,side);
        return content;
    }
    (int Chapter,int Row,int Start,int End)? spoken;
    // Follow the voice sentence by sentence. Labels and VoiceOver focus stay as they are, only the look changes.
    void UpdateSpoken()
    {
        var player=AudioPlayer.Shared;
        (int Chapter,int Row,int Start,int End)? now=null;
        if(active && speaking && player.Chapter<book.Chapters.Length && ready.Contains(player.Chapter)) {
            var lines=book.Chapters[player.Chapter].Paragraphs;
            if(player.Row<lines.Length) {
                var (start,end)=ReadingNavigation.SentenceRange(lines[player.Row],player.Offset);
                now=(player.Chapter,player.Row,start,end);
            }
        }
        if(now==spoken) return;
        var before=spoken;
        spoken=now;
        void Paint((int Chapter,int Row,int Start,int End)? place) {
            if(place is {} at && ready.Contains(at.Chapter) && at.Row<book.Chapters[at.Chapter].Paragraphs.Length &&
                TableView.CellAt(NSIndexPath.FromRowSection(at.Row,at.Chapter)) is {} cell)
                cell.ContentConfiguration=ParagraphContent(at.Chapter,at.Row);
        }
        Paint(before);
        Paint(now);
        if(now is {} current) KeepSpokenVisible(current.Chapter,current.Row,current.Start);
    }
    // A paragraph can be taller than the screen at large sizes, so the spoken sentence may leave it.
    void KeepSpokenVisible(int c,int n,int start)
    {
        if(!IsPlayingThisBook || needsForegroundReveal || userDragging || UIAccessibility.IsVoiceOverRunning) return;
        var inset=TableView.AdjustedContentInset;
        double height=TableView.Bounds.Height-inset.Top-inset.Bottom,top=TableView.ContentOffset.Y+inset.Top;
        var rect=TableView.RectForRowAtIndexPath(NSIndexPath.FromRowSection(n,c));
        if(rect.Height<height*.8) return;
        double y=rect.Y+rect.Height*start/Math.Max(1,book.Chapters[c].Paragraphs[n].Length);
        if(y<top || y>top+height*.75) ScrollTo(y-height*.2,animated:UI.Animate);
    }
    void Configure(UITableViewCell cell,int c,int n)
    {
        bool saved=marked.Contains((c,n));
        if(saved) {
            if(cell.AccessoryView is not UIImageView) {
                var mark=new UIImageView(UIImage.GetSystemImage("bookmark.fill")) {
                    TintColor=UIColor.SystemRed,IsAccessibilityElement=false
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
        UI.Report(marked.Contains((c,n))?"已添加书签":"已删除书签");
    }
    public override void RowSelected(UITableView table,NSIndexPath path)
    {
        table.DeselectRow(path,false);
        int n=path.Row,c=path.Section;
        if(!ready.Contains(c)) {
            // Retry in place while listening, so the voice does not jump to that chapter.
            if(IsPlayingThisBook) {failed.Remove(c);Warm(c);} else Change(c,0);
            return;
        }
        // Looking at the choices does not interrupt listening. Only a choice does.
        if(!IsPlayingThisBook) {
            SelectPosition(c,n,true);
            Persist(db=>db.RecordHistory(book,chapter,row,openedAt));
        }
        var sheet=UIAlertController.Create($"第 {n+1} 段",null,UIAlertControllerStyle.ActionSheet);
        sheet.AddAction(UIAlertAction.Create(marked.Contains((c,n))?"删除书签":"添加书签",UIAlertActionStyle.Default,_=>Bookmark(c,n)));
        sheet.AddAction(UIAlertAction.Create("从本段朗读",UIAlertActionStyle.Default,_=>StartAt(c,n)));
        sheet.AddAction(UIAlertAction.Create("取消",UIAlertActionStyle.Cancel,null));
        if(sheet.PopoverPresentationController is {} popover && table.CellAt(path) is {} source) {
            popover.SourceView=source;
            popover.SourceRect=source.Bounds;
        }
        PresentViewController(sheet,UI.Animate,null);
    }
    void StartAt(int c,int n)
    {
        if(!active || !ready.Contains(c)) return;
        chapter=c;
        row=n;
        offset=0;
        SyncChapterButtons();
        Start(n);
    }
    void OpenBookSearch()
    {
        if(!active || PresentedViewController!=null) return;
        PresentViewController(BookSearchSheet.Create(book,(c,r,at)=>JumpTo(new(c,r,at),JumpKind.Search)),UI.Animate,null);
    }
    internal async void JumpTo(Cursor to,JumpKind? kind)
    {
        int targetChapter=to.Chapter;
        if(!active || targetChapter<0 || targetChapter>=book.Chapters.Length) return;
        CancelPendingFocus();
        CancelChapterAnnounce();
        var from=Here;
        bool wasPlaying=IsPlayingThisBook;
        if(wasPlaying) Pause();
        if(loading is {} prev) { loading=null; requestedChapter=null; prev.Cancel(); }
        using var task=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        loading=task;
        try {
            await LoadSection(targetChapter,task.Token);
            if(!active || task.IsCancellationRequested || loading!=task) return;
            int clampedRow=Math.Clamp(to.Row,0,Math.Max(0,book.Chapters[targetChapter].Paragraphs.Length-1));
            SelectPosition(targetChapter,clampedRow,true);
            offset=Math.Clamp(to.Offset,0,Math.Max(0,Lines[row].Length-1));
            Screens.RecordJump(book,from,new(chapter,row,offset),kind);
            AudioPlayer.Shared.SelectLocation(book,chapter,row,offset);
            Persist(db=>db.RecordHistory(book,chapter,row,openedAt));
            SyncChapterButtons();
            Reveal(true,focusParagraph:true);
            UI.Haptic();
        } catch(OperationCanceledException) {}
        catch(Exception ex) {
            if(active && loading==task) this.Notice("无法跳转到该位置",ex.Message);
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
        void Group(params UIMenuElement[] children)=>
            items.Add(UIMenu.Create("",null,UIMenuIdentifier.None,UIMenuOptions.DisplayInline,children));
        bool saved=marked.Contains((chapter,selected));
        Group(Item("搜索","magnifyingglass",OpenBookSearch),
            Item("跳转历史","arrow.uturn.backward",()=>this.Push(Screens.Jumps(book,(p,to)=>Choose(p,to,null)))),
            Item("查看书签","bookmark",()=>this.Push(Screens.Marks(book,(p,c,r)=>Choose(p,new(c,r),JumpKind.Bookmark)))),
            Item(saved?"删除当前书签":"添加当前书签",saved?"bookmark.slash":"bookmark.fill",()=>Bookmark(chapter,selected)));
        var steps=new List<UIMenuElement>();
        if(StepOrigin>0) steps.Add(Item("上一章","backward.end",()=>StepChapter(-1)));
        if(StepOrigin+1<book.Chapters.Length) steps.Add(Item("下一章","forward.end",()=>StepChapter(1)));
        steps.Add(Item("跳到指定段落","number",()=>this.Input("跳到指定段落",$"请输入 1 到 {Lines.Length} 之间的段落编号",(selected+1).ToString(),text=>{
            if(!int.TryParse(text,out int target) || target<1 || target>Lines.Length) {
                this.Notice("段落编号超出范围",$"可输入 1 到 {Lines.Length}"); return;
            }
            var from=Here;
            if(IsPlayingThisBook) Pause();
            SelectPosition(chapter,target-1,true);
            Screens.RecordJump(book,from,new(chapter,row),JumpKind.Paragraph);
            AudioPlayer.Shared.SyncPosition(book,chapter,row,0);
            Persist(db=>db.RecordHistory(book,chapter,row,openedAt));
            Reveal(true);
        })));
        Group(steps.ToArray());
        var listening=new List<UIMenuElement> {DistanceMenu(),SleepMenu()};
        if(SleepReturn.For(book.Id)) listening.Add(Item("回到定时开始处","moon.zzz",SleepReturn.Go));
        if(speaking) listening.Add(Item("停止朗读","stop.circle",Stop,destructive:true));
        Group(listening.ToArray());
        var rest=new List<UIMenuElement>();
        if(book.Source!="" && Db.ShelfPosition(book.Id)!=null) rest.Add(UIMenu.Create("离线下载",UIImage.GetSystemImage("arrow.down.circle"),
            UIMenuIdentifier.None,(UIMenuOptions)0,[
                Item("下载全书","arrow.down.circle",()=>DownloadCenter.Shared.Start(book.Id)),
                Item($"下载后面 {Offline.Ahead} 章","arrow.down.to.line",()=>DownloadCenter.Shared.Start(book.Id,Here.Chapter))
            ]));
        rest.Add(Item("阅读与听书设置","textformat.size",()=>this.Push(Screens.Preferences())));
        Group(rest.ToArray());
        return items.ToArray();
    }
    async void Change(int c,int n,bool listening=false,bool focusContent=true)
    {
        if(!active) return;
        CancelPendingFocus();
        CancelChapterAnnounce();
        if(c<0 || c>=book.Chapters.Length) {
            UI.Report(c<0?"已是第一章":"已是最后一章");
            return;
        }
        if(loading is {} prevLoad) {
            loading=null;
            requestedChapter=null;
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
        using var notice=ready.Contains(c)?null:new BusyNotice(this,"正在加载章节");
        try {
            await LoadSection(c,task.Token);
            if(!active || task.IsCancellationRequested || loading!=task) return;
            SelectPosition(c,n,true);
            AudioPlayer.Shared.SelectLocation(book,chapter,row);
            Persist(db=>db.RecordHistory(book,chapter,row,openedAt));
            SyncChapterButtons();
            // Keep VoiceOver focus on toolbar Next/Previous buttons when triggered from toolbar.
            Reveal(focusContent,alignTop:true);
            if(!focusContent) {
                UI.Haptic();
                AnnounceChapterSwitch(chapter);
            }
        } catch(OperationCanceledException) {
            if(active && loading==task) UI.Report("加载章节超时，请重试");
        } catch(Exception ex) {
            if(active && loading==task) this.Notice("未能切换章节",ex.Message);
        } finally {
            if(loading==task) {
                loading=null;
                requestedChapter=null;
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
