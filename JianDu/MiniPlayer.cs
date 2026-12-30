using CoreGraphics;
using Foundation;
using UIKit;
using ReadBox;

sealed class MiniPlayerBar : UIView
{
    readonly UIView card=new() {
        TranslatesAutoresizingMaskIntoConstraints=false
    };
    readonly UIVisualEffectView backdrop=new(UIBlurEffect.FromStyle(UIBlurEffectStyle.SystemThinMaterial)) {
        TranslatesAutoresizingMaskIntoConstraints=false
    };
    readonly UIImageView coverView=new() {
        ContentMode=UIViewContentMode.ScaleAspectFill,
        ClipsToBounds=true,
        IsAccessibilityElement=false,
        TranslatesAutoresizingMaskIntoConstraints=false
    };
    readonly UIButton titleButton=new(UIButtonType.System) {
        TranslatesAutoresizingMaskIntoConstraints=false,
        HorizontalAlignment=UIControlContentHorizontalAlignment.Leading
    };
    readonly UILabel titleLabel=new() {
        Font=UIFont.PreferredSubheadline ?? UI.BodyFont,
        TextColor=UIColor.Label,
        Lines=1,
        LineBreakMode=UILineBreakMode.TailTruncation,
        AdjustsFontForContentSizeCategory=true,
        IsAccessibilityElement=false,
        TranslatesAutoresizingMaskIntoConstraints=false
    };
    readonly UILabel subtitleLabel=new() {
        Font=UIFont.PreferredCaption1 ?? UI.BodyFont,
        TextColor=UI.DetailColor,
        Lines=1,
        LineBreakMode=UILineBreakMode.TailTruncation,
        AdjustsFontForContentSizeCategory=true,
        IsAccessibilityElement=false,
        TranslatesAutoresizingMaskIntoConstraints=false
    };
    readonly AdjustableButton playButton=new(primary:true) {
        TranslatesAutoresizingMaskIntoConstraints=false
    };
    readonly UIButton nextButton=new(UIButtonType.System) {
        TranslatesAutoresizingMaskIntoConstraints=false
    };

    // UIKit holds the context menu delegate weakly.
    readonly MiniPlayMenuDelegate playMenu=new();
    public Action? OpenReader;

    public MiniPlayerBar()
    {
        TranslatesAutoresizingMaskIntoConstraints=false;
        BackgroundColor=UIColor.Clear;

        // Apple Books floating frosted card with subtle elevation shadow.
        card.Layer.CornerRadius=16;
        card.Layer.ShadowColor=UIColor.Black.CGColor;
        card.Layer.ShadowOpacity=0.12f;
        card.Layer.ShadowRadius=10;
        card.Layer.ShadowOffset=new CGSize(0,3);
        AddSubview(card);

        backdrop.Layer.CornerRadius=16;
        backdrop.Layer.MasksToBounds=true;
        backdrop.Layer.BorderWidth=0.5f;
        backdrop.Layer.BorderColor=UIColor.Separator.CGColor;
        card.AddSubview(backdrop);

        titleLabel.Font=UI.Bold(UIFont.PreferredSubheadline);

        coverView.Layer.CornerRadius=5;
        var coverWidth=coverView.WidthAnchor.ConstraintEqualTo(30);
        coverWidth.Priority=999;
        var textStack=new UIStackView([titleLabel,subtitleLabel]) {
            Axis=UILayoutConstraintAxis.Vertical,
            Spacing=2,
            UserInteractionEnabled=false,
            TranslatesAutoresizingMaskIntoConstraints=false
        };
        var titleRow=new UIStackView([coverView,textStack]) {
            Axis=UILayoutConstraintAxis.Horizontal,
            Alignment=UIStackViewAlignment.Center,
            Spacing=10,
            UserInteractionEnabled=false,
            TranslatesAutoresizingMaskIntoConstraints=false
        };
        titleButton.AddSubview(titleRow);
        titleButton.IsAccessibilityElement=true;
        titleButton.AccessibilityIdentifier="miniplayer.book";
        titleButton.TouchUpInside+=(_,_)=>OpenReader?.Invoke();

        playButton.AccessibilityIdentifier="miniplayer.play";
        playButton.AccessibilityHint="调整数值可快进或快退";
        playButton.TouchUpInside+=(_,_)=>AudioPlayer.Shared.Toggle();
        playButton.Adjust=forward=>{
            if(!AudioPlayer.Shared.HasBook || AudioPlayer.Shared.IsBusy || AudioPlayer.Shared.Interrupted) return;
            playButton.AccessibilityValue=playButton.AccessibilityValue=="\u200B"?"\u200B\u200B":"\u200B";
            AudioPlayer.Shared.Seek(forward);
        };
        playButton.MagicTap=()=>AudioPlayer.Shared.PerformMagicTap();
        // Visual (non-VoiceOver) vertical swipe and long-press menu mirror the VoiceOver seek gestures.
        var swipeUp=new UISwipeGestureRecognizer(()=>{
            if(AudioPlayer.Shared.HasBook) AudioPlayer.Shared.Seek(true);
        }) {Direction=UISwipeGestureRecognizerDirection.Up};
        var swipeDown=new UISwipeGestureRecognizer(()=>{
            if(AudioPlayer.Shared.HasBook) AudioPlayer.Shared.Seek(false);
        }) {Direction=UISwipeGestureRecognizerDirection.Down};
        playButton.AddGestureRecognizer(swipeUp);
        playButton.AddGestureRecognizer(swipeDown);
        playButton.AddInteraction(new UIContextMenuInteraction(playMenu));

        nextButton.SetImage(UIImage.GetSystemImage("forward.end.fill"),UIControlState.Normal);
        nextButton.TintColor=UIColor.Label;
        nextButton.IsAccessibilityElement=true;
        nextButton.AccessibilityLabel="下一章";
        nextButton.AccessibilityIdentifier="miniplayer.next";
        nextButton.TouchUpInside+=(_,_)=>AudioPlayer.Shared.NextChapter();

        var row=new UIStackView([titleButton,playButton,nextButton]) {
            Axis=UILayoutConstraintAxis.Horizontal,
            Alignment=UIStackViewAlignment.Center,
            Spacing=8,
            TranslatesAutoresizingMaskIntoConstraints=false
        };
        card.AddSubview(row);

        var safe=SafeAreaLayoutGuide;
        NSLayoutConstraint.ActivateConstraints([
            card.LeadingAnchor.ConstraintEqualTo(safe.LeadingAnchor,10),
            card.TrailingAnchor.ConstraintEqualTo(safe.TrailingAnchor,-10),
            card.TopAnchor.ConstraintEqualTo(TopAnchor,4),
            card.BottomAnchor.ConstraintEqualTo(BottomAnchor,-8),

            backdrop.LeadingAnchor.ConstraintEqualTo(card.LeadingAnchor),
            backdrop.TrailingAnchor.ConstraintEqualTo(card.TrailingAnchor),
            backdrop.TopAnchor.ConstraintEqualTo(card.TopAnchor),
            backdrop.BottomAnchor.ConstraintEqualTo(card.BottomAnchor),

            coverWidth,
            coverView.HeightAnchor.ConstraintEqualTo(42),

            titleRow.LeadingAnchor.ConstraintEqualTo(titleButton.LeadingAnchor),
            titleRow.TrailingAnchor.ConstraintEqualTo(titleButton.TrailingAnchor),
            titleRow.TopAnchor.ConstraintGreaterThanOrEqualTo(titleButton.TopAnchor,4),
            titleRow.BottomAnchor.ConstraintLessThanOrEqualTo(titleButton.BottomAnchor,-4),
            titleRow.CenterYAnchor.ConstraintEqualTo(titleButton.CenterYAnchor),

            titleButton.HeightAnchor.ConstraintGreaterThanOrEqualTo(44),
            nextButton.WidthAnchor.ConstraintEqualTo(44),
            nextButton.HeightAnchor.ConstraintEqualTo(44),

            row.LeadingAnchor.ConstraintEqualTo(card.LeadingAnchor,12),
            row.TrailingAnchor.ConstraintEqualTo(card.TrailingAnchor,-8),
            row.TopAnchor.ConstraintEqualTo(card.TopAnchor,6),
            row.BottomAnchor.ConstraintEqualTo(card.BottomAnchor,-6)
        ]);
        titleButton.SetContentHuggingPriority(100,UILayoutConstraintAxis.Horizontal);
        titleButton.SetContentCompressionResistancePriority(250,UILayoutConstraintAxis.Horizontal);
        Refresh();
    }

#if READBOX_TAB_ACCESSORY
    // The accessory already supplies shape, material and shadow.
    public void JoinSystemAccessory()
    {
        backdrop.Hidden=true;
        card.Layer.ShadowOpacity=0;
    }
#endif
    public override void LayoutSubviews()
    {
        base.LayoutSubviews();
        bool compact=UI.Large || Bounds.Width<375;
        playButton.SetCompact(compact);
        coverView.Hidden=compact || !AudioPlayer.Shared.HasBook;
        subtitleLabel.Hidden=UI.Large || !AudioPlayer.Shared.HasBook;
        backdrop.Layer.BorderColor=UIColor.Separator.CGColor;
        if(card.Bounds.Width>0 && card.Bounds.Height>0) {
            using var path=UIBezierPath.FromRoundedRect(card.Bounds,16f);
            card.Layer.ShadowPath=path.CGPath;
        }
    }

    sealed class MiniPlayMenuDelegate : UIContextMenuInteractionDelegate
    {
        public override UIContextMenuConfiguration? GetConfigurationForMenu(UIContextMenuInteraction interaction,CGPoint location)
        {
            if(!AudioPlayer.Shared.HasBook) return null;
            return UIContextMenuConfiguration.Create(null,null,_=>UIMenu.Create("朗读控制",[
                UIAction.Create("快退",UIImage.GetSystemImage("gobackward"),null,_=>AudioPlayer.Shared.Seek(false)),
                UIAction.Create("快进",UIImage.GetSystemImage("goforward"),null,_=>AudioPlayer.Shared.Seek(true)),
                UIAction.Create("下一章",UIImage.GetSystemImage("forward.end"),null,_=>AudioPlayer.Shared.NextChapter())
            ]));
        }
    }

    public void Refresh()
    {
        var player=AudioPlayer.Shared;
        coverView.Hidden=UI.Large || (Bounds.Width>0 && Bounds.Width<375) || !player.HasBook;
        if(player.CurrentBook is {} book) {
            coverView.Image=BookArt.Cover(book.Id,book.Title,()=>State.Db.Cover(book.Id),30f,42f);
            string chapterTitle=book.Chapters[player.Chapter].Title;
            titleLabel.Text=book.Title;
            titleLabel.TextColor=UIColor.Label;
            subtitleLabel.Text=chapterTitle;
            subtitleLabel.Hidden=UI.Large;
            titleButton.Enabled=true;
            titleButton.AccessibilityLabel=$"{(player.IsPlaying?"正在朗读":"已暂停")}，{book.Title}";
            // Voice Control users say what they can see.
            titleButton.SetInputLabels(book.Title,chapterTitle,"打开正文");
            titleButton.AccessibilityValue=chapterTitle;
            titleButton.AccessibilityHint="打开正文";
            titleButton.AccessibilityTraits=UIAccessibilityTrait.Button;
        } else {
            coverView.Image=null;
            titleLabel.Text="未播放";
            titleLabel.TextColor=UI.DetailColor;
            subtitleLabel.Text="";
            subtitleLabel.Hidden=true;
            titleButton.Enabled=false;
            titleButton.AccessibilityLabel="未播放";
            titleButton.AccessibilityValue=null;
            titleButton.AccessibilityHint=null;
            titleButton.AccessibilityTraits=UIAccessibilityTrait.StaticText;
            playButton.AccessibilityValue=null;
        }
        string playTitle=player.IsPlaying?"暂停":"播放";
        playButton.SetPillContent(playTitle,player.IsPlaying?"pause.fill":"play.fill");
        playButton.Enabled=player.HasBook;
        playButton.Alpha=player.HasBook?1f:0.45f;
        playButton.AccessibilityTraits=player.HasBook
            ? UIAccessibilityTrait.Button|UIAccessibilityTrait.Adjustable
            : UIAccessibilityTrait.Button|UIAccessibilityTrait.NotEnabled;

        nextButton.Enabled=player.CanNextChapter;
        nextButton.TintColor=player.CanNextChapter?UIColor.Label:UIColor.TertiaryLabel;
        nextButton.AccessibilityTraits=player.CanNextChapter
            ? UIAccessibilityTrait.Button
            : UIAccessibilityTrait.Button|UIAccessibilityTrait.NotEnabled;
    }
}

sealed class RootTabController : UITabBarController, IUINavigationControllerDelegate
{
    readonly MiniPlayerBar miniBar=new();
    const float BarHeight=68f;
    NSLayoutConstraint? playerBottom;
    bool barVisible=true;
    // Hidden downloads. The listener can move it out of the way.
    readonly DownloadBubble bubble=new() {Hidden=true};
    bool bubbleLeft;
    double bubbleLift;
    CGPoint dragStart;
    bool dragging;
    NSObject? activeObserver;
#if READBOX_TAB_ACCESSORY
    // Trial build only: the system places the player and draws its glass on iOS 26 and later.
    UITabAccessory? accessory;
#endif

    public MiniPlayerBar MiniBar => miniBar;

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        var root=View!;
        miniBar.OpenReader=OpenCurrentBook;
        AudioPlayer.Shared.StateChanged+=OnAudioChanged;
        AudioPlayer.Shared.NoticeRequested+=OnAudioNotice;
        ViewControllerSelected+=(_,_)=>UpdateMiniBarVisibility();
        bubble.OnLeft=()=>bubbleLeft;
        bubble.SwitchSide=()=>{bubbleLeft=!bubbleLeft;SettleBubble();UI.Say(bubbleLeft?"已移到左侧":"已移到右侧");};
        bubble.AddGestureRecognizer(new UIPanGestureRecognizer(DragBubble));
        root.AddSubview(bubble);
        DownloadCenter.Shared.Changed+=UpdateBubble;
        DownloadCenter.Shared.JobsChanged+=RefreshDownloads;
        activeObserver=UIApplication.Notifications.ObserveDidBecomeActive((_,_)=>BeginInvokeOnMainThread(SleepReturn.Ask));
#if READBOX_TAB_ACCESSORY
        if(OperatingSystem.IsIOSVersionAtLeast(26)) {
            miniBar.JoinSystemAccessory();
            accessory=new UITabAccessory(miniBar);
            return;
        }
#endif
        root.AddSubview(miniBar);
        // UIKit can attach or replace the system tab bar after ViewDidLoad.
        // Constrain only to the player's own parent, never to UIKit's transient bar.
        playerBottom=miniBar.BottomAnchor.ConstraintEqualTo(root.BottomAnchor);
        NSLayoutConstraint.ActivateConstraints([
            miniBar.LeadingAnchor.ConstraintEqualTo(root.LeadingAnchor),
            miniBar.TrailingAnchor.ConstraintEqualTo(root.TrailingAnchor),
            playerBottom,
            miniBar.HeightAnchor.ConstraintGreaterThanOrEqualTo(BarHeight)
        ]);
    }
    public override void ViewDidAppear(bool animated)
    {
        base.ViewDidAppear(animated);
        SleepReturn.Ask();
    }
    // While the progress sheet is up, the page below waits. The sheet asks again when it has gone.
    internal void RefreshDownloads()
    {
        if(UI.Top()==this && (SelectedViewController as UINavigationController)?.TopViewController is Page {ShowsDownloads:true} page) page.RefreshInPlace();
    }
    void UpdateBubble()
    {
        if(DownloadCenter.Shared.Current is not {} job || DownloadSheet.Visible) {
            if(!bubble.Hidden) { bubble.Hidden=true;UpdateInsets(); }
            return;
        }
        bubble.Render(job);
        if(bubble.Hidden) ShowBubble(focus:false);
    }
    internal void ShowBubble(bool focus)
    {
        if(DownloadCenter.Shared.Current is not {} job) { UpdateBubble();return; }
        bubble.Render(job);
        bool arrived=bubble.Hidden;
        bubble.Hidden=false;
        PlaceBubble();
        UpdateInsets();
        if(arrived && UI.Animate) {
            bubble.Transform=CGAffineTransform.MakeScale(.4f,.4f);
            UIView.Animate(.25,()=>{bubble.Transform=CGAffineTransform.MakeIdentity();});
        }
        if(focus && UIAccessibility.IsVoiceOverRunning) UIAccessibility.PostNotification(UIAccessibilityPostNotification.LayoutChanged,bubble);
    }
    // Above whatever occupies the bottom of the current page: tab bar, mini player or the reader's toolbar.
    double BubbleFloor(UIView root)
    {
        double height=root.Bounds.Height,covered=root.SafeAreaInsets.Bottom;
        void Clear(UIView? bar) {
            if(bar==null || bar.Hidden || bar.Window==null) return;
            var place=bar.ConvertRectToView(bar.Bounds,root);
            if(place.Height>0 && place.Y>height/2) covered=Math.Max(covered,height-place.Y);
        }
        Clear(TabBar);
        if(barVisible) Clear(miniBar);
        if(SelectedViewController is UINavigationController {ToolbarHidden:false} nav) Clear(nav.Toolbar);
        return height-covered-12-DownloadBubble.Size;
    }
    double BubbleCeiling(UIView root)=>root.SafeAreaInsets.Top+60;
    void PlaceBubble()
    {
        if(View is not {} root || bubble.Hidden || dragging || root.Bounds.Width<=0) return;
        double floor=BubbleFloor(root),size=DownloadBubble.Size;
        bubbleLift=Math.Clamp(bubbleLift,0,Math.Max(0,floor-BubbleCeiling(root)));
        double x=bubbleLeft?root.SafeAreaInsets.Left+14:root.Bounds.Width-root.SafeAreaInsets.Right-14-size;
        bubble.Center=new CGPoint(x+size/2,floor-bubbleLift+size/2);
        root.BringSubviewToFront(bubble);
    }
    void SettleBubble()
    {
        if(UI.Animate) UIView.Animate(.25,PlaceBubble); else PlaceBubble();
    }
    void DragBubble(UIPanGestureRecognizer pan)
    {
        if(View is not {} root) return;
        if(pan.State==UIGestureRecognizerState.Began) { dragStart=bubble.Center;dragging=true; }
        var moved=pan.TranslationInView(root);
        var center=new CGPoint(dragStart.X+moved.X,dragStart.Y+moved.Y);
        if(pan.State==UIGestureRecognizerState.Changed) bubble.Center=center;
        if(pan.State is not (UIGestureRecognizerState.Ended or UIGestureRecognizerState.Cancelled or UIGestureRecognizerState.Failed)) return;
        dragging=false;
        bubbleLeft=center.X<root.Bounds.Width/2;
        bubbleLift=BubbleFloor(root)-(center.Y-DownloadBubble.Size/2);
        SettleBubble();
    }
    // Shows a place in a book, whichever page is open.
    public void OpenPlace(string id,Cursor to)
    {
        if(SelectedViewController is not UINavigationController nav) return;
        if(nav.TopViewController is Reader open && open.BookId==id) { open.JumpTo(to,null);return; }
        if(nav.TopViewController is Page page && nav.ViewControllers?.OfType<Reader>().LastOrDefault(x=>x.BookId==id) is {} below) {
            below.Choose(page,to,null);
            return;
        }
        _=OpenSavedPlace(nav,id,to);
    }
    static async Task OpenSavedPlace(UINavigationController nav,string id,Cursor to)
    {
        var owner=nav.TopViewController;
        try {
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var book=await Task.Run(()=>{using var db=new Library(State.DatabasePath,prepared:true);return db.Open(id,false);});
            int c=Math.Clamp(to.Chapter,0,book.Chapters.Length-1);
            await Screens.EnsureChapter(book,c,timeout.Token);
            if(nav.TopViewController!=owner) return;
            var place=new Cursor(c,Math.Clamp(to.Row,0,book.Chapters[c].Paragraphs.Length-1),to.Offset);
            Screens.RecordJump(book,State.Db.ShelfPosition(id) is {} at?new Cursor(at.Chapter,at.Row):null,place,null);
            AudioPlayer.Shared.SelectLocation(book,place.Chapter,place.Row,place.Offset);
            nav.PushViewController(new Reader(book,place.Chapter,place.Row,place.Offset),UI.Animate);
        } catch(Exception ex) {
            owner?.Notice("无法打开正文",ex is OperationCanceledException?"请求超时，请重试。":ex.Message);
        }
    }
    public void AttachNavigationControllers(UINavigationController[] controllers)
    {
        foreach(var nav in controllers) nav.Delegate=this;
        ViewControllers=controllers;
        UpdateMiniBarVisibility();
    }
    void OnAudioChanged()=>BeginInvokeOnMainThread(()=>{
        miniBar.Refresh();
        UpdateMiniBarVisibility();
    });
    void OnAudioNotice(string title,string text)=>BeginInvokeOnMainThread(()=>{
        var target=(SelectedViewController as UINavigationController)?.TopViewController ?? SelectedViewController ?? this;
        target.Notice(title,text);
    });
    [Export("navigationController:willShowViewController:animated:")]
    public void WillShowViewController(UINavigationController nav,UIViewController viewController,bool animated)
    {
        if(SelectedViewController==nav) UpdateMiniBarVisibility(viewController);
    }
    [Export("navigationController:didShowViewController:animated:")]
    public void DidShowViewController(UINavigationController nav,UIViewController viewController,bool animated)
    {
        if(SelectedViewController==nav) UpdateMiniBarVisibility(viewController);
        // The reader's toolbar replaces the tab bar without a layout pass of this view.
        SettleBubble();
    }
    public override void ViewDidLayoutSubviews()
    {
        base.ViewDidLayoutSubviews();
        if(View is not {} root || playerBottom==null) { PlaceBubble();return; }
        root.BringSubviewToFront(miniBar);
        nfloat bottom=root.SafeAreaInsets.Bottom;
        if(barVisible && !TabBar.Hidden && TabBar.IsDescendantOfView(root)) {
            var bar=TabBar.ConvertRectToView(TabBar.Bounds,root);
            if(bar.Height>0 && bar.Y>root.Bounds.Y+root.Bounds.Height/2)
                bottom=(nfloat)Math.Max(bottom,root.Bounds.Y+root.Bounds.Height-bar.Y);
        }
        if(playerBottom.Constant!=-bottom) playerBottom.Constant=-bottom;
        UpdateInsets();
        PlaceBubble();
    }
    void UpdateMiniBarVisibility(UIViewController? incoming=null)
    {
        var activeTop=incoming ?? (SelectedViewController as UINavigationController)?.TopViewController;
        bool show=activeTop!=null && !activeTop.HidesBottomBarWhenPushed && AudioPlayer.Shared.HasActiveSession;
        barVisible=show;
#if READBOX_TAB_ACCESSORY
        // Remove it before a page with its own toolbar arrives. Apps have reported the two overlapping on iOS 26.
        if(OperatingSystem.IsIOSVersionAtLeast(26) && accessory!=null) {
            miniBar.Hidden=false;
            miniBar.AccessibilityElementsHidden=false;
            if(show!=(BottomAccessory!=null)) SetBottomAccessory(show?accessory:null,UI.Animate);
            return;
        }
#endif
        miniBar.Hidden=!show;
        miniBar.AccessibilityElementsHidden=!show;
        if(IsViewLoaded) View?.SetNeedsLayout();
        UpdateInsets();
    }
    void UpdateInsets()
    {
        if(ViewControllers==null) return;
        nfloat inset=barVisible?Math.Max(BarHeight,(float)miniBar.Bounds.Height):0;
        // The last row can scroll clear of the floating download. Pages with their own toolbar keep their layout.
        bool ownToolbar=(SelectedViewController as UINavigationController)?.TopViewController?.HidesBottomBarWhenPushed==true;
        if(!bubble.Hidden && !ownToolbar) inset+=DownloadBubble.Size+12;
        var extra=new UIEdgeInsets(0,0,inset,0);
        foreach(var vc in ViewControllers)
            if(vc.AdditionalSafeAreaInsets!=extra) vc.AdditionalSafeAreaInsets=extra;
    }
    void OpenCurrentBook()
    {
        var player=AudioPlayer.Shared;
        if(player.CurrentBook is not {} book) return;
        if(SelectedViewController is not UINavigationController nav) return;
        if(nav.TopViewController is Reader existing && existing.BookId==book.Id) return;
        int chapter=player.Chapter,row=player.Row;
        if(nav.TopViewController is Page page) {
            page.Work("正在打开正文",async ct=>{
                await Screens.EnsureChapter(book,chapter,ct);
                ct.ThrowIfCancellationRequested();
                if(nav.TopViewController==page && ReferenceEquals(book,player.CurrentBook)) page.Push(new Reader(book,chapter,row));
            });
        } else {
            _ = OpenFromAnyController(nav,book,player.Chapter,player.Row);
        }
    }
    static async Task OpenFromAnyController(UINavigationController nav,Book book,int chapter,int row)
    {
        try {
            var owner=nav.TopViewController;
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await Screens.EnsureChapter(book,chapter,timeout.Token);
            if(nav.TopViewController!=owner || !ReferenceEquals(book,AudioPlayer.Shared.CurrentBook)) return;
            nav.PushViewController(new Reader(book,chapter,row),UI.Animate);
        } catch(Exception ex) {
            nav.TopViewController?.Notice("无法打开正文",ex.Message);
        }
    }
}
