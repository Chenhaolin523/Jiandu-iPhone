using AVFoundation;
using Foundation;
using MediaPlayer;
using UIKit;

partial class Reader
{
    readonly List<(MPRemoteCommand Command,NSObject Token)> controls=[];
    bool ownsSession,resumeAfterCall,interrupted,needsRestart;
    long deadline;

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
    void HandleInterruption(bool began,bool mayResume)
    {
        if(!active || current==null || interrupted==began) return;
        interrupted=began;
        if(began) {
            resumeAfterCall=!paused;
            // Discard the interrupted utterance even if the synthesizer thinks it can continue.
            paused=true;
            needsRestart=true;
            synth?.StopSpeaking(AVSpeechBoundary.Immediate);
            Status();
        } else {
            bool restart=resumeAfterCall && mayResume;
            resumeAfterCall=false;
            if(restart) Resume();
        }
    }
    bool Activate()
    {
        var session=AVAudioSession.SharedInstance();
        // Use Default mode (not SpokenAudio) so VoiceOver UI announcements do not trigger an interruption loop.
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
        SetPlayTitle(paused?"继续":"暂停");
        MPNowPlayingInfoCenter.DefaultCenter.NowPlaying=new MPNowPlayingInfo {
            Title=book.Chapters[chapter].Title,Artist=book.Title,PlaybackRate=paused?0:1
        };
    }
    void Toggle()
    {
        resumeAfterCall=false;
        UI.Haptic();
        if(current==null) {if(loading==null) Start(row);return;}
        if(paused) Resume(); else Pause();
    }
    void Pause()
    {
        if(current==null || paused) return;
        paused=true;sampleTime=0;
        needsRestart=loading!=null || synth?.PauseSpeaking(AVSpeechBoundary.Immediate)!=true;
        if(needsRestart) synth?.StopSpeaking(AVSpeechBoundary.Immediate);
        Status();
    }
    bool Expired()
    {
        if(deadline==0 || Environment.TickCount64<deadline) return false;
        Stop();UI.Say("定时已结束");return true;
    }
    void Resume()
    {
        if(!paused || interrupted || current==null || Expired() || !Activate()) return;
        paused=false;
        Status();
        if(loading==null && (needsRestart || synth?.ContinueSpeaking()!=true)) Speak(row,startAt:offset);
    }
    void Start(int n)
    {
        if(!active || loading!=null) return;
        CancelPendingFocus();
        Stop();
        if(!Activate()) return;
        synth??=new AVSpeechSynthesizer {UsesApplicationAudioSession=true,Delegate=events};
        int minutes=Screens.Minutes[Screens.Option("sleep",Screens.Minutes.Length)];
        if(minutes>0) {
            deadline=Environment.TickCount64+minutes*60000L;
            sleep=NSTimer.CreateScheduledTimer(TimeSpan.FromMinutes(minutes),_=>{Stop();UI.Say("定时已结束");});
        }
        Speak(n,first:true,announceChapter:n==0 && offset==0,startAt:offset);
    }
    void Speak(int n,bool first=false,bool announceChapter=false,int startAt=0)
    {
        if(!active || synth==null || Expired()) return;
        Save(n);
        if(UIApplication.SharedApplication.ApplicationState==UIApplicationState.Active) Reveal(false);
        var prefix=announceChapter?book.Chapters[chapter].Title+"。":"";
        offset=Math.Clamp(startAt,0,Math.Max(0,Lines[n].Length-1));
        utteranceOrigin=offset-prefix.Length;
        sampleTime=0;
        var u=AVSpeechUtterance.FromString(prefix+Lines[n][offset..]);
        var id=State.Prefs.StringForKey("voice");
        u.Voice=(!string.IsNullOrEmpty(id)?AVSpeechSynthesisVoice.FromIdentifier(id):null)
            ?? AVSpeechSynthesisVoice.FromLanguage("zh-CN");
        u.Rate=Screens.Rate;
        if(first && UIAccessibility.IsVoiceOverRunning) u.PreUtteranceDelay=0.65;
        current=u;
        if(first || announceChapter || needsRestart) Status();
        needsRestart=false;
        synth.SpeakUtterance(u);
    }
    void Stop()
    {
        sleep?.Invalidate();sleep?.Dispose();sleep=null;deadline=0;
        if(current!=null && loading!=null) loading.Cancel();
        current=null;paused=false;resumeAfterCall=false;interrupted=false;needsRestart=false;
        synth?.StopSpeaking(AVSpeechBoundary.Immediate);
        SetPlayTitle("播放");
        if(!ownsSession) return;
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