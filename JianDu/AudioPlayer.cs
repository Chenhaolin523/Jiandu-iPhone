using AVFoundation;
using Foundation;
using MediaPlayer;
using UIKit;
using ReadBox;
using static State;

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

sealed class AudioPlayer
{
    public static readonly AudioPlayer Shared=new();

    sealed record QueuedItem(int Chapter,int Row,int Offset,int PrefixLength,AVSpeechUtterance Utterance);
    readonly List<(MPRemoteCommand Command,NSObject Token)> controls=[];
    readonly List<NSObject> audioObservers=[];
    readonly Dictionary<nint,QueuedItem> queue=[];
    readonly HashSet<nint> startedUtterances=[];
    AVSpeechSynthesizer? synth;
    SpeechEvents? synthDelegate;
    AVSpeechUtterance? current;
    CancellationTokenSource? loading;
    NSTimer? sleep,idleRelease,settingsChange;
    int sleepMinutes;
    (string Id,Cursor At)? sleepOrigin;
    (int Chapter,int Row,int Start,int End)? sentence;
    long speechSession,deadline,pausedAtMs,lastAutoResume,sampleTime,listenStarted;
    int queuedChapter,queuedNextRow,retryCount,rapidAutoResumes,sampleOffset,utteranceOrigin;
    double measuredRate;
    bool speaking,paused,ownsSession,resumeAfterCall,interrupted,needsRestart;
    const int Lookahead=4;
    // Keep media commands available while locked. Background suspension is managed by iOS.
    // Release automatically when another app takes audio focus or after 30 minutes idle in foreground.

    public Book? CurrentBook {get;private set;}
    public int Chapter {get;private set;}
    public int Row {get;private set;}
    public int Offset {get;private set;}
    public bool Speaking => speaking;
    public bool Paused => paused;
    public bool IsPlaying => speaking && !paused;
    public bool HasBook => CurrentBook!=null;
    public bool HasActiveSession => ownsSession && speaking && !interrupted && CurrentBook!=null;
    int? pendingChapter;
    public int ChapterTarget => pendingChapter ?? Chapter;
    public bool CanNextChapter => CurrentBook!=null && ChapterTarget+1<CurrentBook.Chapters.Length;
    public bool IsBusy => loading!=null;
    public bool Interrupted => interrupted;
    public double EstimatedRate => measuredRate>0?measuredRate:5.5*Screens.Rate/.5;
    internal long SessionId => speechSession;
    internal AVSpeechUtterance? CurrentUtterance => current;
    internal bool NeedsRestart => needsRestart;
    internal int QueueCount => queue.Count;
    internal MPRemoteCommand[] ActiveCommands => controls.Select(x=>x.Command).ToArray();
    public bool IsBook(string id) => CurrentBook?.Id==id;

    public event Action? StateChanged;
    public event Action<Book,int,int,int>? PositionChanged;
    public event Action<string,string>? NoticeRequested;
    // Raised once per sentence, not once per word.
    public event Action? SentenceChanged;

    // A SetSleep value: stop when the current chapter has been read to its end.
    public const int ChapterEnd=-1;
    public int SleepMinutes => sleepMinutes;
    public string SleepLabel => sleepMinutes==0 ? "关闭" : sleepMinutes==ChapterEnd ? "读完本章" : deadline==0 ? $"{sleepMinutes} 分钟，开始朗读后计时"
        : $"还剩约 {Math.Max(1,(deadline-DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()+59_999)/60_000)} 分钟";
    // One countdown for this listening session. It is not a standing preference.
    public void SetSleep(int minutes)
    {
        CancelSleep();
        sleepMinutes=minutes;
        if(IsPlaying) StartSleep();
    }
    void StartSleep()
    {
        if(sleepMinutes==0 || CurrentBook==null) return;
        // The place to come back to belongs to the book that is playing when the timer ends.
        if(sleepOrigin?.Id!=CurrentBook.Id) { sleepOrigin=(CurrentBook.Id,new(Chapter,Row,Offset));SleepReturn.Clear(); }
        if(sleepMinutes==ChapterEnd || deadline!=0) return;
        deadline=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()+sleepMinutes*60_000L;
        sleep=NSTimer.CreateScheduledTimer(TimeSpan.FromMinutes(sleepMinutes),_=>{
            // Nothing to stop while paused. The next tap on Play should simply play.
            if(paused) {
                resumeAfterCall=false;
                CancelSleep();
            } else EndSleep();
        });
    }
    void CancelSleep()
    {
        sleep?.Invalidate();sleep?.Dispose();sleep=null;
        deadline=0;
        sleepMinutes=0;
        sleepOrigin=null;
    }
    // Queued utterances keep the rate and voice they were created with, so rebuild the queue at the current word.
    // Several quick adjustments cause one restart.
    public void ApplySpeechSettings()
    {
        measuredRate=0;
        settingsChange?.Invalidate();settingsChange?.Dispose();settingsChange=null;
        if(!speaking) return;
        if(paused) { needsRestart=true; return; }
        settingsChange=NSTimer.CreateScheduledTimer(TimeSpan.FromMilliseconds(400),_=>{
            settingsChange=null;
            if(IsPlaying && loading==null && !interrupted) Speak(Row,first:true,startAt:Offset);
        });
    }

#if READBOX_PREVIEW
    internal List<(int Chapter,int Row)>? SpokenRows;
#endif

    static Jump Unit=>(Jump)Screens.Option("jump",7);
    string[] Lines => CurrentBook!.Chapters[Chapter].Paragraphs;

    AudioPlayer()
    {
        audioObservers.Add(AVAudioSession.Notifications.ObserveInterruption((_,e)=>{
            bool began=e.InterruptionType==AVAudioSessionInterruptionType.Began;
            bool resume=!began && e.Option.HasFlag(AVAudioSessionInterruptionOptions.ShouldResume);
            Dispatch(()=>HandleInterruption(began,resume));
        }));
        audioObservers.Add(AVAudioSession.Notifications.ObserveRouteChange((_,e)=>{
            if(e.Reason!=AVAudioSessionRouteChangeReason.OldDeviceUnavailable) return;
            Dispatch(()=>{
                resumeAfterCall=false;
                Pause();
            });
        }));
        audioObservers.Add(AVAudioSession.Notifications.ObserveMediaServicesWereReset((_,_)=>{
            Dispatch(()=>Stop());
        }));
        audioObservers.Add(AVAudioSession.Notifications.ObserveSilenceSecondaryAudioHint((_,e)=>{
            if(e.Hint==AVAudioSessionSilenceSecondaryAudioHintType.Begin)
                Dispatch(()=>{ if(speaking && paused && !interrupted) Stop(); });
        }));
        audioObservers.Add(UIApplication.Notifications.ObserveWillResignActive((_,_)=>{
            SuspendIdleTimer();
        }));
        audioObservers.Add(UIApplication.Notifications.ObserveDidBecomeActive((_,_)=>{
            OnEnterForeground();
        }));
    }
    void OnEnterForeground()
    {
        SuspendIdleTimer();
        if(!speaking || !paused) return;
        bool active=UIApplication.SharedApplication.ApplicationState==UIApplicationState.Active;
        if(PausedAudio.ForegroundTimeout(active,interrupted,pausedAtMs,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) is not {} remaining) return;
        if(remaining==TimeSpan.Zero || AVAudioSession.SharedInstance().OtherAudioPlaying) {
            Stop();
            return;
        }
        idleRelease=NSTimer.CreateScheduledTimer(remaining,_=>OnEnterForeground());
    }
    void SuspendIdleTimer()
    {
        idleRelease?.Invalidate();idleRelease?.Dispose();idleRelease=null;
    }
    void CancelIdleRelease()
    {
        SuspendIdleTimer();
        pausedAtMs=0;
    }
    void ScheduleIdleRelease()
    {
        pausedAtMs=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        OnEnterForeground();
    }

    static void Dispatch(Action action)=>NSRunLoop.Main.BeginInvokeOnMainThread(action);
    Book? pendingExtension;
    void NotifyState()
    {
        if(loading==null && pendingExtension is {} longer) {
            pendingExtension=null;
            ApplyExtension(longer);
        }
        StateChanged?.Invoke();
    }
    void NotifyPosition()
    {
        if(CurrentBook!=null) PositionChanged?.Invoke(CurrentBook,Chapter,Row,Offset);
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
            u=>Dispatch(()=>OnSpeechStarted(sid,u)),
            u=>Dispatch(()=>OnSpeechFinished(sid,u)),
            u=>Dispatch(()=>OnSpeechCancelled(sid,u)),
            (range,u)=>Dispatch(()=>Track(sid,range,u)));
        synth=new AVSpeechSynthesizer {UsesApplicationAudioSession=true,Delegate=synthDelegate};
        return synth;
    }
    internal void HandleInterruption(bool began,bool mayResume)
    {
        if(!speaking || interrupted==began) return;
        interrupted=began;
        if(began) {
            resumeAfterCall=!paused;
            paused=true;
            needsRestart=true;
            RecordListenTime();
            ResetSynth();
            ScheduleIdleRelease();
            UpdateNowPlaying();
            NotifyState();
        } else {
            // A suspended app may receive the end of an interruption before the pending timer fires.
            if(SleepElapsed) {
                resumeAfterCall=false;
                CancelSleep();
            }
            bool restart=resumeAfterCall && mayResume;
            resumeAfterCall=false;
            if(restart) {
                long now=Environment.TickCount64;
                rapidAutoResumes=now-lastAutoResume<5000?rapidAutoResumes+1:1;
                lastAutoResume=now;
                if(rapidAutoResumes<=3) Resume();
            } else if(paused && !mayResume && AVAudioSession.SharedInstance().OtherAudioPlaying) {
                // Another app took ownership of the system audio channel; release ours immediately.
                Stop();
            }
            if(paused) { OnEnterForeground(); NotifyState(); }
        }
    }
    bool Activate()
    {
        var session=AVAudioSession.SharedInstance();
        // Use Default mode (not SpokenAudio) so VoiceOver announcements do not trigger an interruption loop.
        if(!session.SetCategory(AVAudioSessionCategory.Playback.GetConstant()!,AVAudioSessionMode.Default.GetConstant()!,0,out var error) ||
            !session.SetActive(true,out error)) {
            Stop();
            NoticeRequested?.Invoke("无法启动朗读",error?.LocalizedDescription??"请检查音频输出并重试。");
            return false;
        }
        ownsSession=true;
        if(controls.Count==0) {
            void Register(MPRemoteCommand c,Action run) {
                c.Enabled=true;
                var token=c.AddTarget(_=>{
                    Dispatch(()=>{if(ownsSession) run();});
                    return MPRemoteCommandHandlerStatus.Success;
                });
                controls.Add((c,token));
            }
            var remote=MPRemoteCommandCenter.Shared;
            Register(remote.PlayCommand,Resume);
            Register(remote.PauseCommand,()=>{resumeAfterCall=false;Pause();});
            Register(remote.TogglePlayPauseCommand,Toggle);
            Register(remote.StopCommand,()=>Stop());
            Register(remote.PreviousTrackCommand,()=>Seek(false));
            Register(remote.NextTrackCommand,()=>Seek(true));
            Register(remote.SkipBackwardCommand,()=>Seek(false));
            Register(remote.SkipForwardCommand,()=>Seek(true));
            UpdateRemoteDistance();
        }
        return true;
    }
    public void UpdateRemoteDistance()
    {
        if(!ownsSession) return;
        var remote=MPRemoteCommandCenter.Shared;
        bool timed=Unit.Seconds()>0;
        foreach(var command in new[]{remote.SkipForwardCommand,remote.SkipBackwardCommand}) {
            command.Enabled=timed;
            if(timed) command.PreferredIntervals=[Unit.Seconds()];
        }
        remote.NextTrackCommand.Enabled=!timed;
        remote.PreviousTrackCommand.Enabled=!timed;
    }
    void UpdateNowPlaying()
    {
        if(CurrentBook==null || !ownsSession) return;
        MPNowPlayingInfoCenter.DefaultCenter.NowPlaying=new MPNowPlayingInfo {
            Title=CurrentBook.Chapters[Chapter].Title,
            Artist=CurrentBook.Title,
            PlaybackRate=IsPlaying?1:0
        };
    }
    void RecordListenTime()
    {
        if(listenStarted!=0 && CurrentBook!=null)
            Persist(db=>db.Count(CurrentBook.Id,(Environment.TickCount64-listenStarted)/1000));
        listenStarted=0;
    }
    void SavePosition(int c,int n,bool force=false)
    {
        if(CurrentBook==null) return;
        if(c<0 || c>=CurrentBook.Chapters.Length) return;
        var lines=CurrentBook.Chapters[c].Paragraphs;
        if(lines.Length==0) return;
        n=Math.Clamp(n,0,lines.Length-1);
        if(!force && c==Chapter && n==Row) return;
        if(c!=Chapter || n!=Row) Offset=0;
        Chapter=c;
        Row=n;
        Persist(db=>db.Move(CurrentBook.Id,c,n));
        NotifyPosition();
        NotifyState();
    }
    public void SyncPosition(Book book,int c,int n,int off=0)
    {
        if(CurrentBook?.Id!=book.Id) return;
        if(IsPlaying || loading!=null) return;
        CurrentBook=book;
        Chapter=Math.Clamp(c,0,book.Chapters.Length-1);
        Row=book.Chapters[Chapter].Paragraphs.Length>0?Math.Clamp(n,0,book.Chapters[Chapter].Paragraphs.Length-1):0;
        Offset=Math.Max(0,off);
        UpdateNowPlaying();
        NotifyState();
    }
    // An explicit chapter or bookmark selection takes precedence over the last audio cursor.
    public void SelectLocation(Book book,int chapter,int row,int offset=0)
    {
        if(!IsBook(book.Id)) return;
        bool play=IsPlaying;
        if(loading!=null) { var request=loading; loading=null; pendingChapter=null; request.Cancel(); }
        if(play) { needsRestart=true; ResetSynth(); }
        CurrentBook=book;
        Chapter=chapter;
        Row=Math.Clamp(row,0,Lines.Length-1);
        Offset=Math.Clamp(offset,0,Math.Max(0,Lines[Row].Length-1));
        if(play) Speak(Row,first:true,announceChapter:Row==0 && Offset==0,startAt:Offset);
        else { UpdateNowPlaying(); NotifyState(); }
    }
    public bool PerformMagicTap()
    {
        if(!HasBook) return false;
        Toggle();
        return true;
    }
    public void Toggle()
    {
        resumeAfterCall=false;
        if(CurrentBook==null) { UI.Say("未播放"); return; }
        UI.Haptic();
        if(!speaking) {
            if(loading==null) Start(CurrentBook,Chapter,Row,Offset);
            return;
        }
        if(paused) Resume(); else Pause();
    }
    public void Pause()
    {
        if(!speaking || paused) return;
        paused=true;
        sampleTime=0;
        needsRestart=true;
        RecordListenTime();
        ResetSynth();
        ScheduleIdleRelease();
        UpdateNowPlaying();
        NotifyState();
    }
    bool SleepElapsed=>deadline!=0 && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()>=deadline;
    void EndSleep()
    {
        var began=sleepOrigin;
        var ended=new Cursor(Chapter,Row,Offset);
        Stop();
        if(CurrentBook is {} book && began is {} start && start.Id==book.Id && Db.ShelfPosition(book.Id)!=null)
            SleepReturn.Offer(book,start.At,ended);
        else UI.Report("定时已结束");
    }
    void FinishChapter()
    {
        if(sleepMinutes==ChapterEnd) EndSleep();
        else if(Chapter+1<CurrentBook!.Chapters.Length) JumpChapter(Chapter+1,listening:true);
        else { Stop(); UI.Report("已读完全书"); }
    }
    // An update check found more chapters. Listening can then go on past the old end.
    public void Extend(Book longer)
    {
        if(!IsBook(longer.Id)) return;
        // Replacing the book during an awaited chapter load would invalidate its callback.
        if(loading!=null) {
            if(pendingExtension==null || pendingExtension.Chapters.Length<longer.Chapters.Length)
                pendingExtension=longer;
            return;
        }
        ApplyExtension(longer);
        NotifyState();
    }
    void ApplyExtension(Book longer)
    {
        if(CurrentBook is not {} book || book.Id!=longer.Id || longer.Chapters.Length<=book.Chapters.Length) return;
        CurrentBook=Offline.Extended(book,longer);
    }
    bool Expired()
    {
        if(!SleepElapsed) return false;
        EndSleep();
        return true;
    }
    public void Resume()
    {
        if(!paused || interrupted || !speaking || CurrentBook==null) return;
        // The countdown ran out during the pause. Playing again is a new decision, so it starts without one.
        if(SleepElapsed) CancelSleep();
        if(!Activate()) return;
        CancelIdleRelease();
        paused=false;
        StartSleep();
        listenStarted=Environment.TickCount64;
        Persist(db=>db.RecordHistory(CurrentBook,Chapter,Row));
        UpdateNowPlaying();
        NotifyState();
        if(loading==null && (needsRestart || synth==null || synth.ContinueSpeaking()!=true))
            Speak(Row,first:true,startAt:Offset);
    }
    public void Start(Book book,int c,int n,int startAt=0)
    {
        if(loading!=null && IsBook(book.Id)) return;
        CancelIdleRelease();
        Stop(deactivateSession:false,clearBook:false);
        CurrentBook=book;
        Chapter=Math.Clamp(c,0,book.Chapters.Length-1);
        var lines=book.Chapters[Chapter].Paragraphs;
        if(lines.Length==0) {
            _ = LoadAndStartAsync(book,Chapter,n,startAt);
            return;
        }
        Row=Math.Clamp(n,0,lines.Length-1);
        Offset=Math.Clamp(startAt,0,Math.Max(0,lines[Row].Length-1));
        if(!Activate()) return;
        speaking=true;
        paused=false;
        retryCount=0;
        rapidAutoResumes=0;
        listenStarted=Environment.TickCount64;
        Persist(db=>db.RecordHistory(book,Chapter,Row));
        StartSleep();
        Speak(Row,first:true,announceChapter:Row==0 && Offset==0,startAt:Offset);
    }
    async Task LoadAndStartAsync(Book book,int c,int n,int startAt)
    {
        using var task=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        loading=task;
        try {
            await Screens.EnsureChapter(book,c,task.Token);
            task.Token.ThrowIfCancellationRequested();
            if(loading!=task || CurrentBook!=book) return;
            loading=null;
            Start(book,c,n,startAt);
        } catch(Exception ex) {
            if(loading==task) {
                Stop();
                NoticeRequested?.Invoke("无法启动朗读",task.IsCancellationRequested?"请求超时，请重试。":ex.Message);
            }
        } finally { if(loading==task) loading=null; }
    }
    static bool HasSpeakable(string text)
    {
        foreach(char c in text) if(char.IsLetterOrDigit(c)) return true;
        return false;
    }
    void Speak(int n,bool first=false,bool announceChapter=false,int startAt=0)
    {
        if(CurrentBook==null || !speaking || Expired()) return;
        if(Lines.Length==0) return;
        ResetSynth();
        var s=EnsureSynth();
        n=Math.Clamp(n,0,Lines.Length-1);
        Row=n;
        Offset=Math.Clamp(startAt,0,Math.Max(0,Lines[n].Length-1));
        SavePosition(Chapter,n,force:true);
        queuedChapter=Chapter;
        queuedNextRow=n;
        needsRestart=false;
        EnqueueMore(s,first,announceChapter,Offset);
        if(queue.Count==0) {
            FinishChapter();
            return;
        }
        UpdateNowPlaying();
        NotifyState();
    }
    void EnqueueMore(AVSpeechSynthesizer s,bool first,bool announceChapter,int firstOffset)
    {
        if(CurrentBook==null || queuedChapter!=Chapter) return;
        var voiceId=State.Prefs.StringForKey("voice");
        var voice=(!string.IsNullOrEmpty(voiceId)?AVSpeechSynthesisVoice.FromIdentifier(voiceId):null)
            ?? AVSpeechSynthesisVoice.FromLanguage("zh-CN");
        float rate=Screens.Rate;
        bool isFirst=first,needChapter=announceChapter;
        int originRow=queuedNextRow;
        while(queue.Count<Lookahead && queuedNextRow<Lines.Length) {
            int idx=queuedNextRow++;
            int startAt=idx==originRow?Math.Clamp(firstOffset,0,Math.Max(0,Lines[idx].Length-1)):0;
            string prefix=needChapter?CurrentBook.Chapters[Chapter].Title+"。":"";
            string slice=Lines[idx][startAt..];
            if(!HasSpeakable(prefix+slice)) continue;
            var u=AVSpeechUtterance.FromString(prefix+slice);
            u.Voice=voice;
            u.Rate=rate;
            if(isFirst && UIAccessibility.IsVoiceOverRunning) u.PreUtteranceDelay=0.65;
            var item=new QueuedItem(Chapter,idx,startAt,prefix.Length,u);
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
    void Track(long sid,NSRange range,AVSpeechUtterance u)
    {
        if(CurrentBook==null || sid!=speechSession || current?.Handle!=u.Handle || paused || needsRestart || loading!=null) return;
        int pos=(int)range.Location+utteranceOrigin;
        if(pos<0 || pos>=Lines[Row].Length) return;
        Offset=pos;
        if(sentence is not {} known || known.Chapter!=Chapter || known.Row!=Row || pos<known.Start || pos>=known.End) {
            var (start,end)=ReadingNavigation.SentenceRange(Lines[Row],pos);
            sentence=(Chapter,Row,start,end);
            SentenceChanged?.Invoke();
        }
        long now=Environment.TickCount64;
        if(sampleTime!=0 && pos>sampleOffset && now-sampleTime>1000) {
            double speed=ReadingNavigation.Length(Lines[Row].AsSpan(sampleOffset,pos-sampleOffset))*1000/(now-sampleTime);
            if(speed is >=1 and <=40) measuredRate=measuredRate==0?speed:measuredRate*.7+speed*.3;
            sampleTime=0;
        }
        if(sampleTime==0) {sampleTime=now;sampleOffset=pos;}
    }
    internal void OnSpeechStarted(long sid,AVSpeechUtterance u)
    {
        if(CurrentBook==null || sid!=speechSession || !speaking || paused || !queue.TryGetValue(u.Handle,out var item)) return;
        retryCount=0;
        if(!startedUtterances.Add(u.Handle)) return;
#if READBOX_PREVIEW
        SpokenRows?.Add((item.Chapter,item.Row));
#endif
        current=u;
        utteranceOrigin=item.Offset-item.PrefixLength;
        Offset=item.Offset;
        sampleTime=0;
        if(item.Chapter==Chapter && item.Row!=Row) SavePosition(item.Chapter,item.Row);
        if(synth!=null) EnqueueMore(synth,false,false,0);
    }
    internal void OnSpeechFinished(long sid,AVSpeechUtterance u)
    {
        if(sid!=speechSession) return;
        bool hadStarted=startedUtterances.Remove(u.Handle);
        if(!queue.Remove(u.Handle,out var item)) return;
        if(CurrentBook==null || !speaking || paused || loading!=null || needsRestart) return;
        if(Expired()) return;
        if(!hadStarted) {
            if(retryCount<1) {
                retryCount++;
                ResetSynth();
                long retrySid=speechSession;
                NSTimer.CreateScheduledTimer(TimeSpan.FromMilliseconds(250),_=>{
                    if(retrySid==speechSession && CurrentBook!=null && speaking && !paused && loading==null)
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
        FinishChapter();
    }
    internal void OnSpeechCancelled(long sid,AVSpeechUtterance u)
    {
        if(sid!=speechSession || !queue.ContainsKey(u.Handle) || !speaking || paused) return;
        Pause();
    }
    public async void JumpChapter(int targetChapter,bool listening=false)
    {
        if(CurrentBook is not {} book) return;
        if(targetChapter<0 || targetChapter>=book.Chapters.Length) {
            if(!listening) UI.Report(targetChapter<0?"已是第一章":"已是最后一章");
            return;
        }
        // Cancel any in-flight chapter load so consecutive Next/Previous chapter taps always take effect.
        if(loading is {} previous) { loading=null; previous.Cancel(); }
        bool wasPlaying=listening || IsPlaying;
        if(wasPlaying) { CancelIdleRelease(); needsRestart=true; ResetSynth(); }
        using var task=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        loading=task;
        pendingChapter=targetChapter;
        NotifyState();
        try {
            await Screens.EnsureChapter(book,targetChapter,task.Token);
            task.Token.ThrowIfCancellationRequested();
            if(loading!=task || CurrentBook!=book) return;
            if(wasPlaying && Expired()) return;
            pendingChapter=null;
            Chapter=targetChapter;
            Row=0;
            Offset=0;
            Persist(db=>db.Move(book.Id,Chapter,0));
            Persist(db=>db.RecordHistory(book,Chapter,0));
            NotifyPosition();
            UpdateNowPlaying();
            NotifyState();
            if(speaking && !paused) {
                loading=null;
                Speak(0,first:true,announceChapter:true,startAt:0);
            } else {
                UI.Haptic();
                UI.Say(book.Chapters[Chapter].Title);
            }
        } catch(Exception ex) {
            if(loading!=task || CurrentBook!=book) return;
            if(wasPlaying) Stop();
            NoticeRequested?.Invoke("未能切换章节",task.IsCancellationRequested?"请求已取消或超时，请重试。":ex.Message);
        } finally {
            if(loading==task) {
                loading=null;
                pendingChapter=null;
                NotifyState();
            }
        }
    }
    public void NextChapter()
    {
        if(!CanNextChapter) return;
        UI.Haptic();
        JumpChapter(ChapterTarget+1,listening:IsPlaying);
    }
    public async void Seek(bool forward)
    {
        if(CurrentBook is not {} book || loading!=null || interrupted) return;
        using var task=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        loading=task;
        var unit=Unit;
        var from=new Cursor(Chapter,Row,Offset);
        bool wasSpeaking=speaking;
        bool wasPlaying=IsPlaying;
        bool moved=false,chapterChanged=false;
        void SuspendQueue() {
            if(!wasSpeaking || needsRestart || !speaking) return;
            needsRestart=true;
            ResetSynth();
        }
        try {
            async Task<string[]> Load(int c) {
                if(book.Chapters[c].Paragraphs.Length==0) SuspendQueue();
                await Screens.EnsureChapter(book,c,task.Token);
                return book.Chapters[c].Paragraphs;
            }
            var target=await ReadingNavigation.Move(from,unit,forward,book.Chapters.Length,Load,
                unit==Jump.Bookmark?Db.Marks(book.Id):[],EstimatedRate,task.Token);
            if(target is not {} to) {
                if(!wasPlaying) {
                    string edge=unit==Jump.Bookmark?"这个方向没有书签":forward?"已到书末":"已到书首";
                    Dispatch(()=>UI.Report(edge));
                }
                return;
            }
            await Load(to.Chapter);
            task.Token.ThrowIfCancellationRequested();
            if(loading!=task || CurrentBook!=book) return;
            SuspendQueue();
            chapterChanged=to.Chapter!=from.Chapter;
            Chapter=to.Chapter;
            Row=Math.Clamp(to.Row,0,Math.Max(0,book.Chapters[Chapter].Paragraphs.Length-1));
            Offset=Math.Clamp(to.Offset,0,Math.Max(0,book.Chapters[Chapter].Paragraphs[Row].Length-1));
            Persist(db=>db.Move(book.Id,Chapter,Row));
            Persist(db=>db.RecordHistory(book,Chapter,Row));
            moved=true;
            NotifyPosition();
            UpdateNowPlaying();
            NotifyState();
            UI.Haptic();
            if(!wasPlaying) {
                string line=book.Chapters[Chapter].Paragraphs[Row];
                string sentence=ReadingNavigation.SentenceAt(line,Offset);
                string spoken=string.IsNullOrWhiteSpace(sentence)?line:sentence;
                if(chapterChanged) spoken=book.Chapters[Chapter].Title+"。"+spoken;
                var position=new Cursor(Chapter,Row,Offset);
                Dispatch(()=>{
                    if(!IsPlaying && CurrentBook?.Id==book.Id && new Cursor(Chapter,Row,Offset)==position)
                        UI.Say(spoken);
                });
            }
        } catch(Exception ex) {
            if(loading!=task) return;
            if(!task.IsCancellationRequested) NoticeRequested?.Invoke("无法跳转",ex.Message);
            else Dispatch(()=>UI.Report("跳转已超时"));
        } finally {
            if(loading==task) {
                loading=null;
                if(speaking && needsRestart && !paused && CurrentBook==book)
                    Speak(Row,first:false,announceChapter:moved && chapterChanged,startAt:Offset);
                if(pendingExtension!=null) NotifyState();
            }
        }
    }
    public void Stop(bool clearBook=false)=>Stop(deactivateSession:true,clearBook:clearBook);
    void Stop(bool deactivateSession,bool clearBook)
    {
        CancelIdleRelease();
        settingsChange?.Invalidate();settingsChange?.Dispose();settingsChange=null;
        // Starting at another paragraph passes through here too and must keep the running countdown.
        if(deactivateSession) CancelSleep();
        if(loading is {} request) { loading=null; pendingChapter=null; request.Cancel(); }
        RecordListenTime();
        speaking=false;paused=false;resumeAfterCall=false;interrupted=false;needsRestart=false;
        ResetSynth();
        if(clearBook) { CurrentBook=null; Chapter=0; Row=0; Offset=0; }
        if(deactivateSession && ownsSession) {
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
        NotifyState();
    }
}
