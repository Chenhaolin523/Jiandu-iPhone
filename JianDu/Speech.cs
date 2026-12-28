using AVFoundation;
using Foundation;
using MediaPlayer;
using UIKit;

sealed class SpeechEvents(
    Action<AVSpeechUtterance> started,
    Action<AVSpeechUtterance> finished,
    Action<AVSpeechUtterance> cancelled,
    Action<NSRange,AVSpeechUtterance> tracking) : AVSpeechSynthesizerDelegate
{
    public override void DidStartSpeechUtterance(AVSpeechSynthesizer s,AVSpeechUtterance u)=>started(u);
    public override void DidFinishSpeechUtterance(AVSpeechSynthesizer s,AVSpeechUtterance u)=>finished(u);
    public override void DidCancelSpeechUtterance(AVSpeechSynthesizer s,AVSpeechUtterance u)=>cancelled(u);
    public override void WillSpeakRangeOfSpeechString(AVSpeechSynthesizer s,NSRange range,AVSpeechUtterance u)=>tracking(range,u);
}

partial class Reader
{
    sealed record QueuedItem(int Chapter,int Row,int Offset,int PrefixLength,AVSpeechUtterance Utterance);
    readonly List<(MPRemoteCommand Command,NSObject Token)> controls=[];
    readonly Dictionary<nint,QueuedItem> queue=[];
    readonly HashSet<nint> startedUtterances=[];
    SpeechEvents? synthDelegate;
    long speechSession,deadline,lastAutoResume;
    int queuedChapter,queuedNextRow,retryCount,rapidAutoResumes;
    bool speaking,ownsSession,resumeAfterCall,interrupted,needsRestart;
    const int Lookahead=4;

    void ObserveAudio()
    {
        observers.Add(AVAudioSession.Notifications.ObserveInterruption((_,e)=>{
            bool began=e.InterruptionType==AVAudioSessionInterruptionType.Began;
            bool resume=!began && e.Option.HasFlag(AVAudioSessionInterruptionOptions.ShouldResume);
            BeginInvokeOnMainThread(()=>HandleInterruption(began,resume));
        }));
        observers.Add(AVAudioSession.Notifications.ObserveRouteChange((_,e)=>{
            if(e.Reason!=AVAudioSessionRouteChangeReason.OldDeviceUnavailable) return;
            BeginInvokeOnMainThread(()=>{
                resumeAfterCall=false;
                if(active) Pause();
            });
        }));
    }
    // Always discard and recreate AVSpeechSynthesizer on stop/pause/seek/interruption to avoid iOS stuck-buffer repeats.
    void ResetSynth()
    {
        speechSession++;
        queue.Clear();
        startedUtterances.Clear();
        current=null;
        if(synth!=null) {
            synth.Delegate=null;
            synth.PauseSpeaking(AVSpeechBoundary.Immediate);
            synth.StopSpeaking(AVSpeechBoundary.Immediate);
            synth.Dispose();
            synth=null;
        }
        synthDelegate=null;
    }
    AVSpeechSynthesizer EnsureSynth()
    {
        if(synth!=null) return synth;
        long sid=speechSession;
        synthDelegate=new SpeechEvents(
            u=>BeginInvokeOnMainThread(()=>OnSpeechStarted(sid,u)),
            u=>BeginInvokeOnMainThread(()=>OnSpeechFinished(sid,u)),
            u=>BeginInvokeOnMainThread(()=>OnSpeechCancelled(sid,u)),
            (range,u)=>BeginInvokeOnMainThread(()=>Track(sid,range,u)));
        synth=new AVSpeechSynthesizer {UsesApplicationAudioSession=true,Delegate=synthDelegate};
        return synth;
    }
    void HandleInterruption(bool began,bool mayResume)
    {
        if(!active || !speaking || interrupted==began) return;
        interrupted=began;
        if(began) {
            resumeAfterCall=!paused;
            paused=true;
            needsRestart=true;
            ResetSynth();
            Status();
        } else {
            bool restart=resumeAfterCall && mayResume;
            resumeAfterCall=false;
            if(restart) {
                long now=Environment.TickCount64;
                rapidAutoResumes=now-lastAutoResume<5000?rapidAutoResumes+1:1;
                lastAutoResume=now;
                if(rapidAutoResumes<=3) Resume();
            }
        }
    }
    bool Activate()
    {
        var session=AVAudioSession.SharedInstance();
        // Use Default mode (not SpokenAudio) so VoiceOver announcements do not trigger an interruption loop.
        if(!session.SetCategory(AVAudioSessionCategory.Playback.GetConstant()!,AVAudioSessionMode.Default.GetConstant()!,0,out var error) ||
            !session.SetActive(true,out error)) {
            Stop();
            this.Notice("无法启动朗读",error?.LocalizedDescription??"请检查音频输出并重试。");
            return false;
        }
        ownsSession=true;
        if(controls.Count==0) {
            void Register(MPRemoteCommand c,Action run) {
                c.Enabled=true;
                var token=c.AddTarget(_=>{
                    BeginInvokeOnMainThread(()=>{if(active && ownsSession) run();});
                    return MPRemoteCommandHandlerStatus.Success;
                });
                controls.Add((c,token));
            }
            var remote=MPRemoteCommandCenter.Shared;
            Register(remote.PlayCommand,Resume);
            Register(remote.PauseCommand,()=>{resumeAfterCall=false;Pause();});
            Register(remote.TogglePlayPauseCommand,Toggle);
            Register(remote.StopCommand,Stop);
            Register(remote.PreviousTrackCommand,()=>Seek(false));
            Register(remote.NextTrackCommand,()=>Seek(true));
            Register(remote.SkipBackwardCommand,()=>Seek(false));
            Register(remote.SkipForwardCommand,()=>Seek(true));
            RemoteDistance();
        }
        return true;
    }
    void Status()
    {
        string label=paused?"继续":"暂停";
        if(playButton.AccessibilityLabel!=label) SetPlayTitle(label);
        MPNowPlayingInfoCenter.DefaultCenter.NowPlaying=new MPNowPlayingInfo {
            Title=book.Chapters[chapter].Title,Artist=book.Title,PlaybackRate=paused?0:1
        };
    }
    void Toggle()
    {
        resumeAfterCall=false;
        UI.Haptic();
        if(!speaking) {if(loading==null) Start(row);return;}
        if(paused) Resume(); else Pause();
    }
    void Pause()
    {
        if(!speaking || paused) return;
        paused=true;sampleTime=0;
        needsRestart=true;
        ResetSynth();
        Status();
    }
    bool Expired()
    {
        if(deadline==0 || Environment.TickCount64<deadline) return false;
        Stop();UI.Say("定时已结束");return true;
    }
    void Resume()
    {
        if(!paused || interrupted || !speaking || Expired() || !Activate()) return;
        paused=false;
        Status();
        if(loading==null && (needsRestart || synth==null || synth.ContinueSpeaking()!=true))
            Speak(row,first:true,startAt:offset);
    }
    void Start(int n)
    {
        if(!active || loading!=null) return;
        CancelPendingFocus();
        Stop(deactivateSession:false);
        if(!Activate()) return;
        speaking=true;
        retryCount=0;
        rapidAutoResumes=0;
        int minutes=Screens.Minutes[Screens.Option("sleep",Screens.Minutes.Length)];
        if(minutes>0) {
            deadline=Environment.TickCount64+minutes*60000L;
            sleep=NSTimer.CreateScheduledTimer(TimeSpan.FromMinutes(minutes),_=>{Stop();UI.Say("定时已结束");});
        }
        Speak(n,first:true,announceChapter:n==0 && offset==0,startAt:offset);
    }
    static bool HasSpeakable(string text)
    {
        foreach(char c in text) if(char.IsLetterOrDigit(c)) return true;
        return false;
    }
    void Speak(int n,bool first=false,bool announceChapter=false,int startAt=0)
    {
        if(!active || !speaking || Expired()) return;
        ResetSynth();
        var s=EnsureSynth();
        n=Math.Clamp(n,0,Lines.Length-1);
        Save(n,force:true);
        offset=Math.Clamp(startAt,0,Math.Max(0,Lines[n].Length-1));
        if(UIApplication.SharedApplication.ApplicationState==UIApplicationState.Active) Reveal(false);
        queuedChapter=chapter;
        queuedNextRow=n;
        needsRestart=false;
        EnqueueMore(s,first,announceChapter,offset);
        if(queue.Count==0) {
            if(chapter+1<book.Chapters.Length) Change(chapter+1,0,true);
            else { Stop(); UI.Say("已读完全书"); }
            return;
        }
        Status();
    }
    void EnqueueMore(AVSpeechSynthesizer s,bool first,bool announceChapter,int firstOffset)
    {
        if(queuedChapter!=chapter) return;
        var voiceId=State.Prefs.StringForKey("voice");
        var voice=(!string.IsNullOrEmpty(voiceId)?AVSpeechSynthesisVoice.FromIdentifier(voiceId):null)
            ?? AVSpeechSynthesisVoice.FromLanguage("zh-CN");
        float rate=Screens.Rate;
        bool isFirst=first,needChapter=announceChapter;
        int originRow=queuedNextRow;
        while(queue.Count<Lookahead && queuedNextRow<Lines.Length) {
            int idx=queuedNextRow++;
            int startAt=idx==originRow?Math.Clamp(firstOffset,0,Math.Max(0,Lines[idx].Length-1)):0;
            string prefix=needChapter?book.Chapters[chapter].Title+"。":"";
            string slice=Lines[idx][startAt..];
            if(!HasSpeakable(prefix+slice)) continue;
            var u=AVSpeechUtterance.FromString(prefix+slice);
            u.Voice=voice;
            u.Rate=rate;
            if(isFirst && UIAccessibility.IsVoiceOverRunning) u.PreUtteranceDelay=0.65;
            var item=new QueuedItem(chapter,idx,startAt,prefix.Length,u);
            queue[u.Handle]=item;
            if(current==null) {
                current=u;
                utteranceOrigin=item.Offset-item.PrefixLength;
                sampleTime=0;
            }
            s.SpeakUtterance(u);
            isFirst=false;
            needChapter=false;
        }
    }
    void OnSpeechStarted(long sid,AVSpeechUtterance u)
    {
        if(sid!=speechSession || !active || !speaking || paused || !queue.TryGetValue(u.Handle,out var item)) return;
        retryCount=0;
        if(!startedUtterances.Add(u.Handle)) return;
#if READBOX_PREVIEW
        spokenRows?.Add((item.Chapter,item.Row));
#endif
        current=u;
        utteranceOrigin=item.Offset-item.PrefixLength;
        offset=item.Offset;
        sampleTime=0;
        if(item.Chapter==chapter && item.Row!=row) {
            Save(item.Row);
            if(UIApplication.SharedApplication.ApplicationState==UIApplicationState.Active) Reveal(false);
        }
        if(synth!=null) EnqueueMore(synth,false,false,0);
    }
    void OnSpeechFinished(long sid,AVSpeechUtterance u)
    {
        if(sid!=speechSession) return;
        bool hadStarted=startedUtterances.Remove(u.Handle);
        if(!queue.Remove(u.Handle,out var item)) return;
        if(!active || !speaking || paused || loading!=null || needsRestart) return;
        if(Expired()) return;
        if(!hadStarted) {
            if(retryCount<1) {
                retryCount++;
                ResetSynth();
                long retrySid=speechSession;
                NSTimer.CreateScheduledTimer(TimeSpan.FromMilliseconds(250),_=>{
                    if(retrySid==speechSession && active && speaking && !paused && loading==null)
                        Speak(item.Row,first:true,announceChapter:item.PrefixLength>0,startAt:item.Offset);
                });
            } else {
                Stop();
            }
            return;
        }
        if(queue.Count>0) {
            if(synth!=null) EnqueueMore(synth,false,false,0);
            return;
        }
        if(queuedNextRow<Lines.Length && synth!=null) {
            EnqueueMore(synth,false,false,0);
            if(queue.Count>0) return;
        }
        if(chapter+1<book.Chapters.Length) Change(chapter+1,0,true);
        else { Stop(); UI.Say("已读完全书"); }
    }
    void OnSpeechCancelled(long sid,AVSpeechUtterance u)
    {
        // Intentional stops have already invalidated the session. If iOS cancels
        // a live utterance, keep the position and allow an explicit resume.
        if(sid!=speechSession || !queue.ContainsKey(u.Handle) || !speaking || paused) return;
        Pause();
    }
    void Stop()=>Stop(deactivateSession:true);
    void Stop(bool deactivateSession)
    {
        sleep?.Invalidate();sleep?.Dispose();sleep=null;deadline=0;
        if(speaking && loading!=null) loading.Cancel();
        speaking=false;paused=false;resumeAfterCall=false;interrupted=false;needsRestart=false;
        ResetSynth();
        SetPlayTitle("播放");
        ClearPlayValue();
        if(!deactivateSession || !ownsSession) return;
        ownsSession=false;
        foreach(var (command,token) in controls) {
            command.Enabled=false;
            command.RemoveTarget(token);
            token.Dispose();
        }
        controls.Clear();
        MPNowPlayingInfoCenter.DefaultCenter.NowPlaying=null!;
        AVAudioSession.SharedInstance().SetActive(false,AVAudioSessionSetActiveOptions.NotifyOthersOnDeactivation,out _);
    }
}