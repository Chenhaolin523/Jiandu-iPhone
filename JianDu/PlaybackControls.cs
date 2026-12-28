using Foundation;
using UIKit;
using ReadBox;
using MediaPlayer;
using static State;

sealed class AdjustableButton : UIButton
{
    public Action<bool>? Adjust;
    public Func<bool>? MagicTap;
    public AdjustableButton(bool primary=false) : base(CoreGraphics.CGRect.Empty)
    {
        var font=UIFont.PreferredSubheadline ?? UI.BodyFont;
        if(primary && font.FontDescriptor.CreateWithTraits(UIFontDescriptorSymbolicTraits.Bold) is {} bold &&
            UIFont.FromDescriptor(bold,0) is {} weighted)
            font=weighted;
        SetTitleColor(primary?UIColor.White:UIColor.Label,UIControlState.Normal);
        BackgroundColor=primary?UIColor.FromRGB(0,86,179):UIColor.SecondarySystemFill;
        Layer.CornerRadius=14;
        Layer.MasksToBounds=true;
        TitleLabel!.Font=font;
        TitleLabel.AdjustsFontForContentSizeCategory=true;
        ShowsLargeContentViewer=true;
        AddInteraction(new UILargeContentViewerInteraction(null));
        IsAccessibilityElement=true;
        AccessibilityTraits=UIAccessibilityTrait.Button|UIAccessibilityTrait.Adjustable;
        TitleLabel!.AdjustsFontSizeToFitWidth=true;
        TitleLabel.MinimumScaleFactor=.35f;
        WidthAnchor.ConstraintEqualTo(56).Active=true;
        HeightAnchor.ConstraintGreaterThanOrEqualTo(44).Active=true;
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
    double measuredRate;
    long sampleTime;
    int sampleOffset,utteranceOrigin;
    void SetPlayTitle(string title)
    {
        playButton.SetTitle(title,UIControlState.Normal);
        playButton.AccessibilityLabel=title;
        playButton.LargeContentTitle=title;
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
            if(!active || loading!=null || interrupted) return;
            AcknowledgePlayAdjust();
            Seek(forward);
        };
        playButton.MagicTap=PerformMagicTap;
        playButton.TouchUpInside+=(_,_)=>Toggle();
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
        distanceButton.SetTitle(Short[index],UIControlState.Normal);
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
        if(ownsSession) RemoteDistance();
    }
    // iOS Lock Screen and Control Center treat skip-interval and next/previous track as mutually exclusive.
    void RemoteDistance()
    {
        var remote=MPRemoteCommandCenter.Shared;
        bool timed=Unit.Seconds()>0;
        foreach(var command in new[]{remote.SkipForwardCommand,remote.SkipBackwardCommand}) {
            command.Enabled=timed;
            if(timed) command.PreferredIntervals=[Unit.Seconds()];
        }
        remote.NextTrackCommand.Enabled=!timed;
        remote.PreviousTrackCommand.Enabled=!timed;
    }
    void Track(long sid,Foundation.NSRange range,AVFoundation.AVSpeechUtterance u)
    {
        if(sid!=speechSession || current?.Handle!=u.Handle || paused || needsRestart || loading!=null) return;
        int pos=(int)range.Location+utteranceOrigin;
        if(pos<0 || pos>=Lines[row].Length) return;
        offset=pos;
        long now=Environment.TickCount64;
        if(sampleTime!=0 && pos>sampleOffset && now-sampleTime>1000) {
            double speed=ReadingNavigation.Length(Lines[row].AsSpan(sampleOffset,pos-sampleOffset))*1000/(now-sampleTime);
            if(speed is >=1 and <=40) measuredRate=measuredRate==0?speed:measuredRate*.7+speed*.3;
            sampleTime=0;
        }
        if(sampleTime==0) {sampleTime=now;sampleOffset=pos;}
    }
    async void Seek(bool forward)
    {
        if(!active || loading!=null || interrupted) return;
        using var task=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        loading=task;
        var unit=Unit;
        var from=new Cursor(chapter,row,offset);
        bool playing=speaking;
        bool moved=false,chapterChanged=false;
        // Do not let the old queue advance while an uncached destination loads.
        // A failed or out-of-range seek resumes from the captured position.
        void SuspendQueue() {
            if(!playing || needsRestart || !speaking) return;
            needsRestart=true;
            ResetSynth();
        }
        try {
            async Task<string[]> Load(int c) {
                if(!ready.Contains(c)) SuspendQueue();
                await LoadSection(c,task.Token);
                return book.Chapters[c].Paragraphs;
            }
            var target=await ReadingNavigation.Move(from,unit,forward,book.Chapters.Length,Load,
                unit==Jump.Bookmark?Db.Marks(book.Id):[],measuredRate>0?measuredRate:5.5*Screens.Rate/.5,task.Token);
            if(target is not {} to) {
                if(!playing || paused) {
                    string edge=unit==Jump.Bookmark?"这个方向没有书签":forward?"已到书末":"已到书首";
                    BeginInvokeOnMainThread(()=>UI.Say(edge));
                }
                return;
            }
            await Load(to.Chapter);
            if(!active || task.IsCancellationRequested) return;
            SuspendQueue();
            chapterChanged=to.Chapter!=from.Chapter;
            SelectPosition(to.Chapter,to.Row,true);
            offset=to.Offset;
            moved=true;
            // Keep VoiceOver on the adjustable control for successive jumps.
            Reveal(false);
            Haptic();
            if(!playing || paused) {
                string sentence=ReadingNavigation.SentenceAt(Lines[row],offset);
                string spoken=string.IsNullOrWhiteSpace(sentence)?Lines[row]:sentence;
                if(chapterChanged) spoken=book.Chapters[chapter].Title+"。"+spoken;
                var position=new Cursor(chapter,row,offset);
                BeginInvokeOnMainThread(()=>{
                    if(active && (!speaking || paused) && new Cursor(chapter,row,offset)==position) UI.Say(spoken);
                });
            }
        } catch(Exception ex) {
            if(active && !task.IsCancellationRequested) this.Notice("无法跳转",ex.Message);
            else if(active) BeginInvokeOnMainThread(()=>UI.Say("跳转已超时"));
        } finally {
            loading=null;
            if(playing && speaking && needsRestart && !paused && active)
                Speak(row,first:false,announceChapter:moved && chapterChanged,startAt:offset);
        }
    }
}