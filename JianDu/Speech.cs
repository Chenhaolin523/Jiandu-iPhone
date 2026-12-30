using AVFoundation;
using UIKit;
using Foundation;
using ReadBox;
using static State;

partial class Reader
{
    bool IsAudioBook => AudioPlayer.Shared.IsBook(book.Id);
    bool speaking => IsAudioBook && AudioPlayer.Shared.Speaking;
    bool IsPlayingThisBook => IsAudioBook && AudioPlayer.Shared.IsPlaying;

    bool AttachAudio()
    {
        UpdateCheck.CatalogChanged+=OnCatalogChanged;
        AudioPlayer.Shared.StateChanged+=OnAudioStateChanged;
        AudioPlayer.Shared.PositionChanged+=OnAudioPositionChanged;
        AudioPlayer.Shared.SentenceChanged+=UpdateSpoken;
        bool resumed=ApplyAudioCursor(ExpectedAudioCursor());
        needsForegroundReveal=false;
        SyncPlayButton();
        SyncChapterButtons();
        UpdateSpoken();
        return resumed && (speaking || offset>0);
    }
    Cursor ExpectedAudioCursor()
    {
        if(needsForegroundReveal && !speaking) {
            if(Db.ShelfPosition(book.Id) is {} saved) return new(saved.Chapter,saved.Row);
            if(IsAudioBook) return new(AudioPlayer.Shared.Chapter,AudioPlayer.Shared.Row);
        }
        return new(chapter,row,offset);
    }
    bool ApplyAudioCursor(Cursor expected)
    {
        var player=AudioPlayer.Shared;
        if(player.CurrentBook is not {} current ||
           ReadingNavigation.AudioCursor(book,current,new(player.Chapter,player.Row,player.Offset),
               player.Speaking,expected) is not {} position) return false;
        int c=position.Chapter;
        if(book.Chapters[c].Paragraphs.Length==0) book.Chapters[c]=current.Chapters[c];
        if(ready.Add(c)) ReloadPreservingViewport(c);
        (chapter,row,offset)=position;
        return true;
    }
    void OnCatalogChanged(Book update)
    {
        if(!active || update.Id!=book.Id) return;
        var longer=Offline.Extended(book,update);
        if(ReferenceEquals(longer,book)) return;
        int count=book.Chapters.Length;
        book=longer;
        TableView.InsertSections(NSIndexSet.FromNSRange(new NSRange(count,book.Chapters.Length-count)),UITableViewRowAnimation.None);
        SyncChapterButtons();
    }
    void DetachAudio()
    {
        UpdateCheck.CatalogChanged-=OnCatalogChanged;
        AudioPlayer.Shared.StateChanged-=OnAudioStateChanged;
        AudioPlayer.Shared.PositionChanged-=OnAudioPositionChanged;
        AudioPlayer.Shared.SentenceChanged-=UpdateSpoken;
    }
    void OnAudioStateChanged()=>BeginInvokeOnMainThread(()=>{
        if(!active) return;
        SyncPlayButton();
        SyncChapterButtons();
        UpdateSpoken();
    });
    void OnAudioPositionChanged(Book activeBook,int c,int r,int _) =>BeginInvokeOnMainThread(()=>{
        if(!active || activeBook.Id!=book.Id) return;
        var player=AudioPlayer.Shared;
        if(!ReferenceEquals(player.CurrentBook,activeBook) || player.Chapter!=c || player.Row!=r) return;
        if(UIApplication.SharedApplication.ApplicationState!=UIApplicationState.Active) {
            needsForegroundReveal=true;
            return;
        }
        // Get the live offset instead of replaying a value queued at the start of the paragraph.
        if(!ApplyAudioCursor(new(c,r))) return;
        SyncChapterButtons();
        UpdateSpoken();
        if(!needsForegroundReveal) Reveal(false);
    });
    void SyncFromAudioOnForeground()
    {
        if(!active || (!needsForegroundReveal && !speaking)) return;
        CancelPendingFocus();
        userDragging=false;
        var before=new Cursor(chapter,row,offset);
        var expected=ExpectedAudioCursor();
        if(!ApplyAudioCursor(expected) && !speaking && expected.Chapter>=0 && expected.Chapter<book.Chapters.Length) {
            int c=expected.Chapter;
            if(!ready.Contains(c)) {
                var cached=book.Chapters[c].Paragraphs.Length>0
                    ? book.Chapters[c].Paragraphs
                    : Db.ReadChapter(book.Id,c,book.Chapters[c].Url);
                if(cached is {Length:>0}) {
                    book.Chapters[c]=book.Chapters[c] with {Paragraphs=cached};
                    if(ready.Add(c)) ReloadPreservingViewport(c);
                }
            }
            if(ready.Contains(c) && book.Chapters[c].Paragraphs.Length>0) {
                chapter=c;
                row=Math.Clamp(expected.Row,0,Lines.Length-1);
                if(before.Chapter!=chapter || before.Row!=row) offset=0;
            }
        }
        SyncPlayButton();
        SyncChapterButtons();
        if(IsPlayingThisBook || needsForegroundReveal || before!=new Cursor(chapter,row,offset)) {
            needsForegroundReveal=false;
            commitReadingPosition=false;
            bool focus=!IsPlayingThisBook && PresentedViewController==null;
            Reveal(focus,alignTop:true,focusParagraph:true);
            lastReadingY=TableView.ContentOffset.Y;
        }
    }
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
        Persist(db=>db.RecordHistory(book,chapter,n,openedAt));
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
