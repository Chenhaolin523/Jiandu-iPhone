using Foundation;
using UIKit;
using ReadBox;
using MediaPlayer;
using static State;

sealed class AdjustableButton : UIButton
{
    readonly bool isPrimary;
    bool compact;
    string pillTitle="";
    string? pillSymbol;
    public void SetCompact(bool value)
    {
        if(compact==value) return;
        compact=value;
        SetPillContent(pillTitle,pillSymbol);
    }
    public Action<bool>? Adjust;
    public Func<bool>? MagicTap;
    public AdjustableButton(bool primary=false) : base(CoreGraphics.CGRect.Empty)
    {
        isPrimary=primary;
        var cfg=UIButtonConfiguration.PlainButtonConfiguration;
        cfg.CornerStyle=UIButtonConfigurationCornerStyle.Capsule;
        cfg.ContentInsets=new NSDirectionalEdgeInsets(8,12,8,12);
        cfg.ImagePadding=5;
        if(primary) cfg.BaseForegroundColor=UI.Accent;
        Configuration=cfg;
        ShowsLargeContentViewer=true;
        AddInteraction(new UILargeContentViewerInteraction(null));
        IsAccessibilityElement=true;
        AccessibilityTraits=UIAccessibilityTrait.Button|UIAccessibilityTrait.Adjustable;
        WidthAnchor.ConstraintGreaterThanOrEqualTo(44).Active=true;
        HeightAnchor.ConstraintGreaterThanOrEqualTo(44).Active=true;
    }
    public void SetPillContent(string title,string? symbol=null)
    {
        var cfg=Configuration ?? UIButtonConfiguration.PlainButtonConfiguration;
        pillTitle=title;
        pillSymbol=symbol;
        bool iconOnly=isPrimary && compact && symbol!=null;
        cfg.ContentInsets=new NSDirectionalEdgeInsets(6,iconOnly?8:10,6,iconOnly?8:10);
        cfg.Title=iconOnly?null:title;
        // A toolbar may tint the image and its filled button alike. With one template
        // symbol the play/pause cutout always shows the contrasting material underneath.
        string? icon=symbol switch {
            "play.fill"=>"play.circle.fill",
            "pause.fill"=>"pause.circle.fill",
            _=>symbol
        };
        cfg.Image=string.IsNullOrEmpty(icon)?null:
            UIImage.GetSystemImage(icon,UIImageSymbolConfiguration.Create(iconOnly?27f:22f,UIImageSymbolWeight.Regular));
        Configuration=cfg;
        if(TitleLabel is {} label) {
            label.Lines=1;
            label.AdjustsFontSizeToFitWidth=true;
            label.MinimumScaleFactor=0.65f;
        }
        AccessibilityLabel=title;
        LargeContentTitle=title;
        LargeContentImage=cfg.Image;
    }
    // An icon with a spoken name and a value that says how far one tap goes.
    public void SetIcon(string symbol,string label,string value)
    {
        var cfg=Configuration ?? UIButtonConfiguration.PlainButtonConfiguration;
        cfg.Title=null;
        cfg.Image=UIImage.GetSystemImage(symbol);
        cfg.ContentInsets=new NSDirectionalEdgeInsets(6,6,6,6);
        Configuration=cfg;
        AccessibilityLabel=label;
        AccessibilityValue=value;
        LargeContentTitle=label+"，"+value;
        LargeContentImage=cfg.Image;
    }
    public override void AccessibilityIncrement()=>Adjust?.Invoke(true);
    public override void AccessibilityDecrement()=>Adjust?.Invoke(false);
    public override bool AccessibilityPerformMagicTap()=>MagicTap?.Invoke()??base.AccessibilityPerformMagicTap();
}
sealed class ReadingTable : UITableView
{
    public Func<UIAccessibilityScrollDirection,bool>? Turn;
    public Func<bool>? MagicTap;
    public ReadingTable() : base(CoreGraphics.CGRect.Empty,UITableViewStyle.Grouped) {}
    public override bool AccessibilityPerformMagicTap()=>MagicTap?.Invoke()??base.AccessibilityPerformMagicTap();
    public override bool AccessibilityScroll(UIAccessibilityScrollDirection direction)
    {
        if(direction is UIAccessibilityScrollDirection.Left or UIAccessibilityScrollDirection.Right)
            return Turn?.Invoke(direction)==true;
        return base.AccessibilityScroll(direction);
    }
}

partial class Reader
{
    readonly AdjustableButton playButton=new(primary:true),backButton=new(),forwardButton=new();
    readonly UIBarButtonItem rewind,fastForward;
    static readonly string[] Choices=["15 秒","30 秒","60 秒","按句子","按段落","按章节","按书签"];
    Jump Unit=>(Jump)Screens.Option("jump",Choices.Length);
    int offset;
    void SetPlayTitle(string title)
    {
        playButton.SetPillContent(title,title=="暂停"?"pause.fill":"play.fill");
    }
    void ClearPlayValue()=>playButton.AccessibilityValue=null;
    // VoiceOver may signal an unchanged adjustable value as a boundary.
    // Keep this best-effort acknowledgement local to the rotor.
    void AcknowledgePlayAdjust()
    {
        playButton.AccessibilityValue=playButton.AccessibilityValue=="\u200B"?"\u200B\u200B":"\u200B";
    }
    void SetupButtons()
    {
        SetPlayTitle("播放");
        ClearPlayValue();
        playButton.Adjust=forward=>{
            if(!active || loading!=null || AudioPlayer.Shared.IsBusy || AudioPlayer.Shared.Interrupted) return;
            AcknowledgePlayAdjust();
            Seek(forward);
        };
        playButton.MagicTap=PerformMagicTap;
        playButton.TouchUpInside+=(_,_)=>Toggle();
        // Visual (non-VoiceOver) vertical swipe gestures mirror the VoiceOver fast-forward/rewind behavior.
        var swipeUp=new UISwipeGestureRecognizer(()=>{
            if(active) Seek(true);
        }) {Direction=UISwipeGestureRecognizerDirection.Up};
        var swipeDown=new UISwipeGestureRecognizer(()=>{
            if(active) Seek(false);
        }) {Direction=UISwipeGestureRecognizerDirection.Down};
        playButton.AddGestureRecognizer(swipeUp);
        playButton.AddGestureRecognizer(swipeDown);
        playButton.AccessibilityIdentifier="reader.speech";
        playButton.AccessibilityHint="调整数值可快进或快退";
        foreach(var (button,forward) in new[]{(backButton,false),(forwardButton,true)}) {
            button.AccessibilityIdentifier=forward?"reader.forward":"reader.back";
            button.AccessibilityHint="调整数值可更改距离";
            button.Adjust=up=>SetDistance((int)Unit+(up?1:-1));
            button.MagicTap=PerformMagicTap;
            button.TouchUpInside+=(_,_)=>Seek(forward);
        }
        RefreshDistance();
    }
    void Haptic()=>UI.Haptic();
    void SetDistance(int index)
    {
        if(index<0 || index>=Choices.Length || (int)Unit==index) return;
        Prefs.SetInt(index,"jump");
        RefreshDistance();
        Haptic();
    }
    void RefreshDistance()
    {
        int seconds=Unit.Seconds();
        string value=(seconds>0?"约 ":"")+Choices[(int)Unit];
        backButton.SetIcon(seconds>0?$"gobackward.{seconds}":"backward.fill","快退",value);
        forwardButton.SetIcon(seconds>0?$"goforward.{seconds}":"forward.fill","快进",value);
        AudioPlayer.Shared.UpdateRemoteDistance();
    }
    UIMenu DistanceMenu()=>UIMenu.Create("快进和快退距离",UIImage.GetSystemImage("arrow.left.and.right"),UIMenuIdentifier.None,(UIMenuOptions)0,
        Choices.Select((name,i)=>{
            var choice=UIAction.Create(name,null,null,_=>SetDistance(i));
            choice.State=(int)Unit==i?UIMenuElementState.On:UIMenuElementState.Off;
            return choice;
        }).ToArray());
    UIMenu SleepMenu()
    {
        var player=AudioPlayer.Shared;
        return UIMenu.Create(player.SleepMinutes==0?"定时停止":$"定时停止，{player.SleepLabel}",UIImage.GetSystemImage("moon"),UIMenuIdentifier.None,(UIMenuOptions)0,
            Screens.Minutes.Select(minutes=>{
                var choice=UIAction.Create(Screens.SleepName(minutes),null,null,_=>{
                    player.SetSleep(minutes);
                    Haptic();
                    BeginInvokeOnMainThread(()=>UI.Report(minutes==0?"已关闭定时":player.SleepLabel.StartsWith('还')?$"{minutes} 分钟后停止":$"定时：{player.SleepLabel}"));
                });
                choice.State=player.SleepMinutes==minutes?UIMenuElementState.On:UIMenuElementState.Off;
                return choice;
            }).ToArray());
    }
    async void Seek(bool forward)
    {
        if(!active || loading!=null) return;
        if(IsAudioBook && AudioPlayer.Shared.Speaking) {
            AudioPlayer.Shared.Seek(forward);
            return;
        }
        using var task=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        loading=task;
        var unit=Unit;
        var from=new Cursor(chapter,row,offset);
        try {
            async Task<string[]> Load(int c) {
                await LoadSection(c,task.Token);
                return book.Chapters[c].Paragraphs;
            }
            var target=await ReadingNavigation.Move(from,unit,forward,book.Chapters.Length,Load,
                unit==Jump.Bookmark?Db.Marks(book.Id):[],AudioPlayer.Shared.EstimatedRate,task.Token);
            if(target is not {} to) {
                string edge=unit==Jump.Bookmark?"这个方向没有书签":forward?"已到书末":"已到书首";
                BeginInvokeOnMainThread(()=>UI.Report(edge));
                return;
            }
            await Load(to.Chapter);
            if(!active || task.IsCancellationRequested) return;
            bool chapterChanged=to.Chapter!=from.Chapter;
            SelectPosition(to.Chapter,to.Row,true);
            offset=to.Offset;
            AudioPlayer.Shared.SyncPosition(book,chapter,row,offset);
            Persist(db=>db.RecordHistory(book,chapter,row,openedAt));
            Reveal(false);
            Haptic();
            string sentence=ReadingNavigation.SentenceAt(Lines[row],offset);
            string spoken=string.IsNullOrWhiteSpace(sentence)?Lines[row]:sentence;
            if(chapterChanged) spoken=book.Chapters[chapter].Title+"。"+spoken;
            var position=new Cursor(chapter,row,offset);
            BeginInvokeOnMainThread(()=>{
                if(active && !IsPlayingThisBook && new Cursor(chapter,row,offset)==position) UI.Say(spoken);
            });
        } catch(Exception ex) {
            if(loading!=task) return;
            if(active && !task.IsCancellationRequested) this.Notice("无法跳转",ex.Message);
            else if(active) BeginInvokeOnMainThread(()=>UI.Report("跳转已超时"));
        } finally {
            if(loading==task) loading=null;
        }
    }
}
