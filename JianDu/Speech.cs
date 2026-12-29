using AVFoundation;
using UIKit;
using ReadBox;
using static State;

partial class Reader
{
    bool IsAudioBook => AudioPlayer.Shared.IsBook(book.Id);
    bool speaking => IsAudioBook && AudioPlayer.Shared.Speaking;
    bool IsPlayingThisBook => IsAudioBook && AudioPlayer.Shared.IsPlaying;

    void AttachAudio()
    {
        AudioPlayer.Shared.StateChanged+=OnAudioStateChanged;
        AudioPlayer.Shared.PositionChanged+=OnAudioPositionChanged;
        if(IsAudioBook && AudioPlayer.Shared.Speaking) {
            int c=AudioPlayer.Shared.Chapter,r=AudioPlayer.Shared.Row,off=AudioPlayer.Shared.Offset;
            if(c>=0 && c<book.Chapters.Length && AudioPlayer.Shared.CurrentBook is {} current && AdoptChapter(current,c)) {
                chapter=c;
                row=Math.Clamp(r,0,book.Chapters[c].Paragraphs.Length-1);
                offset=Math.Clamp(off,0,Math.Max(0,book.Chapters[c].Paragraphs[row].Length-1));
            }
        }
        SyncPlayButton();
        SyncChapterButtons();
    }
    bool AdoptChapter(Book current,int c)
    {
        if(c>=current.Chapters.Length || current.Chapters[c].Url!=book.Chapters[c].Url ||
            current.Chapters[c].Paragraphs.Length==0) return false;
        if(book.Chapters[c].Paragraphs.Length==0) book.Chapters[c]=current.Chapters[c];
        if(ready.Add(c)) ReloadPreservingViewport(c);
        return true;
    }
    void DetachAudio()
    {
        AudioPlayer.Shared.StateChanged-=OnAudioStateChanged;
        AudioPlayer.Shared.PositionChanged-=OnAudioPositionChanged;
    }
    void OnAudioStateChanged()=>BeginInvokeOnMainThread(()=>{
        if(!active) return;
        SyncPlayButton();
        SyncChapterButtons();
    });
    void OnAudioPositionChanged(Book activeBook,int c,int r,int off)=>BeginInvokeOnMainThread(()=>{
        if(!active || activeBook.Id!=book.Id) return;
        if(c<0 || c>=book.Chapters.Length) return;
        var player=AudioPlayer.Shared;
        if(!ReferenceEquals(player.CurrentBook,activeBook) || player.Chapter!=c || player.Row!=r ||
            !AdoptChapter(activeBook,c)) return;
        chapter=c;
        row=Math.Clamp(r,0,book.Chapters[c].Paragraphs.Length-1);
        offset=Math.Clamp(off,0,Math.Max(0,book.Chapters[c].Paragraphs[row].Length-1));
        SyncChapterButtons();
        if(UIApplication.SharedApplication.ApplicationState==UIApplicationState.Active) Reveal(false);
    });
    void SyncPlayButton()
    {
        UpdateReadingClock();
        // Always show "暂停" when playing and "播放" when stopped or paused (never "继续").
        string label=IsPlayingThisBook?"暂停":"播放";
        if(playButton.AccessibilityLabel!=label) SetPlayTitle(label);
        if(!IsPlayingThisBook && !speaking) ClearPlayValue();
    }
    void Toggle()
    {
        CancelPendingFocus();
        if(IsAudioBook && AudioPlayer.Shared.Speaking) {
            AudioPlayer.Shared.Toggle();
            // Magic Tap asks for the new button label in the same UIKit event.
            SyncPlayButton();
            return;
        }
        UI.Haptic();
        if(loading==null) Start(row);
    }
    void Start(int n)
    {
        if(!active || loading!=null) return;
        CancelPendingFocus();
        n=Math.Clamp(n,0,Lines.Length-1);
        Save(n,force:true);
        Db.RecordHistory(book,chapter,n,openedAt);
        AudioPlayer.Shared.Start(book,chapter,n,offset);
        SyncPlayButton();
    }
    void Pause()
    {
        if(IsAudioBook) AudioPlayer.Shared.Pause();
        SyncPlayButton();
    }
    void Resume()
    {
        if(IsAudioBook) AudioPlayer.Shared.Resume();
        SyncPlayButton();
    }
    void Stop()
    {
        if(IsAudioBook) AudioPlayer.Shared.Stop();
        SyncPlayButton();
    }
}
