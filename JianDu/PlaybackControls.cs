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
        var cfg=primary ? UIButtonConfiguration.FilledButtonConfiguration : UIButtonConfiguration.GrayButtonConfiguration;
        cfg.CornerStyle=UIButtonConfigurationCornerStyle.Capsule;
        cfg.ContentInsets=new NSDirectionalEdgeInsets(8,12,8,12);
        cfg.ImagePadding=5;
        if(primary) {
            cfg.BaseBackgroundColor=UIColor.FromRGB(0,86,179);
            cfg.BaseForegroundColor=UIColor.White;
        } else {
            cfg.BaseForegroundColor=UIColor.Label;
        }
        Configuration=cfg;
        ShowsLargeContentViewer=true;
        AddInteraction(new UILargeContentViewerInteraction(null));
        IsAccessibilityElement=true;
        AccessibilityTraits=UIAccessibilityTrait.Button|UIAccessibilityTrait.Adjustable;
        WidthAnchor.ConstraintGreaterThanOrEqualTo(primary?44:58).Active=true;
        HeightAnchor.ConstraintGreaterThanOrEqualTo(44).Active=true;
    }
    public void SetPillContent(string title,string? symbol=null)
    {
        var cfg=Configuration ?? (isPrimary ? UIButtonConfiguration.FilledButtonConfiguration : UIButtonConfiguration.GrayButtonConfiguration);
        pillTitle=title;
        pillSymbol=symbol;
        bool iconOnly=isPrimary && compact && symbol!=null;
        cfg.ContentInsets=new NSDirectionalEdgeInsets(6,iconOnly?8:10,6,iconOnly?8:10);
        cfg.Title=iconOnly?null:title;
        cfg.Image=(!string.IsNullOrEmpty(symbol))
            ? UIImage.GetSystemImage(symbol,UIImageSymbolConfiguration.Create(UIImageSymbolScale.Small))
            : null;
        Configuration=cfg;
        if(TitleLabel is {} label) {
            label.Lines=1;
            label.AdjustsFontSizeToFitWidth=true;
            label.MinimumScaleFactor=0.65f;
        }
        AccessibilityLabel=title;
        LargeContentTitle=title;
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
    readonly AdjustableButton playButton=new(primary:true),distanceButton=new();
    readonly UIBarButtonItem distance;
    static readonly string[] Choices=["15 秒","30 秒","60 秒","按句子","按段落","按章节","按书签"];
    static readonly string[] Short=["15秒","30秒","60秒","句子","段落","章节","书签"];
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
        playButton.AccessibilityHint="向上轻扫快进，向下轻扫快退";
        distanceButton.AccessibilityIdentifier="reader.jump";
        distanceButton.AccessibilityHint="上下轻扫调整，轻点两下选择距离或跳转";
        distanceButton.Adjust=forward=>SetDistance((int)Unit+(forward?1:-1));
        distanceButton.MagicTap=PerformMagicTap;
        distanceButton.ShowsMenuAsPrimaryAction=true;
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
        int index=(int)Unit;
        string label=(Unit.Seconds()>0?"约 ":"")+Choices[index];
        distanceButton.SetPillContent(Short[index]);
        distanceButton.LargeContentTitle="快进/快退距离，"+label;
        distanceButton.AccessibilityLabel="快进/快退距离";
        distanceButton.AccessibilityValue=label;
        var choices=Choices.Select((name,i)=>{
            var choice=UIAction.Create(name,null,null,_=>SetDistance(i));
            choice.State=index==i?UIMenuElementState.On:UIMenuElementState.Off;
            return choice;
        }).ToArray();
        distanceButton.Menu=UIMenu.Create("快进/快退距离",new UIMenuElement[]{
            UIAction.Create("快退 · "+label,UIImage.GetSystemImage("gobackward"),null,_=>Seek(false)),
            UIAction.Create("快进 · "+label,UIImage.GetSystemImage("goforward"),null,_=>Seek(true)),
            UIMenu.Create("",null,UIMenuIdentifier.None,UIMenuOptions.DisplayInline,choices)
        });
        AudioPlayer.Shared.UpdateRemoteDistance();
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
                BeginInvokeOnMainThread(()=>UI.Say(edge));
                return;
            }
            await Load(to.Chapter);
            if(!active || task.IsCancellationRequested) return;
            bool chapterChanged=to.Chapter!=from.Chapter;
            SelectPosition(to.Chapter,to.Row,true);
            offset=to.Offset;
            AudioPlayer.Shared.SyncPosition(book,chapter,row,offset);
            Db.RecordHistory(book,chapter,row,openedAt);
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
            else if(active) BeginInvokeOnMainThread(()=>UI.Say("跳转已超时"));
        } finally {
            if(loading==task) loading=null;
        }
    }
}