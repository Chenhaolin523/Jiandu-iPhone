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
            if(c>=0 && c<book.Chapters.Length && book.Chapters[c].Paragraphs.Length>0) {
                chapter=c;
                row=Math.Clamp(r,0,book.Chapters[c].Paragraphs.Length-1);
                offset=Math.Clamp(off,0,Math.Max(0,book.Chapters[c].Paragraphs[row].Length-1));
            }
        }
        SyncPlayButton();
    }
    void DetachAudio()
    {
        AudioPlayer.Shared.StateChanged-=OnAudioStateChanged;
        AudioPlayer.Shared.PositionChanged-=OnAudioPositionChanged;
    }
    void OnAudioStateChanged()=>BeginInvokeOnMainThread(()=>{
        if(!active) return;
        SyncPlayButton();
    });
    void OnAudioPositionChanged(Book activeBook,int c,int r,int off)=>BeginInvokeOnMainThread(()=>{
        if(!active || activeBook.Id!=book.Id) return;
        if(c<0 || c>=book.Chapters.Length) return;
        bool needReload=book.Chapters[c].Paragraphs.Length>0 && ready.Add(c);
        if(needReload) ReloadPreservingViewport(c);
        if(!ready.Contains(c)) return;
        chapter=c;
        row=Math.Clamp(r,0,book.Chapters[c].Paragraphs.Length-1);
        offset=Math.Clamp(off,0,Math.Max(0,book.Chapters[c].Paragraphs[row].Length-1));
        if(UIApplication.SharedApplication.ApplicationState==UIApplicationState.Active) Reveal(false);
    });
    void SyncPlayButton()
    {
        // Always show "暂停" when playing and "播放" when stopped or paused (never "继续").
        string label=IsPlayingThisBook?"暂停":"播放";
        if(playButton.AccessibilityLabel!=label) SetPlayTitle(label);
        if(!IsPlayingThisBook && !speaking) ClearPlayValue();
    }
    void Toggle()
    {
        CancelPendingFocus();
        Db.RecordHistory(book,chapter,row);
        if(IsAudioBook && AudioPlayer.Shared.Speaking) {
            AudioPlayer.Shared.Toggle();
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
        Db.RecordHistory(book,chapter,n);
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
