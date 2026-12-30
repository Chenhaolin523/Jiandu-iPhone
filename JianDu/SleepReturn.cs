using Foundation;
using UIKit;
using ReadBox;
using static State;

// Where the last sleep timer began. It is stored, because the app may be gone by the morning.
static class SleepReturn
{
    const string Place="sleepPlace",Note="sleepNote",Unasked="sleepUnasked";
    const long Keep=24*3_600_000L;
    static long Now=>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public static (string Id,Cursor At)? Pending {
        get {
            var parts=(Prefs.StringForKey(Place)??"").Split('|',5);
            if(parts.Length!=5 || !long.TryParse(parts[0],out long at) || !int.TryParse(parts[1],out int c) ||
                !int.TryParse(parts[2],out int r) || !int.TryParse(parts[3],out int o)) return null;
            return Now-at<Keep && Db.ShelfPosition(parts[4])!=null?(parts[4],new Cursor(c,r,o)):null;
        }
    }
    public static bool For(string id)=>Pending?.Id==id;
    public static void Offer(Book book,Cursor began,Cursor ended)
    {
        string Name(int c)=>ReadingNavigation.ChapterLabel(book.Chapters[c].Title,c).Number;
        string sentence=Screens.Quote(book,began);
        Persist(db=>db.AddJump(book.Id,JumpKind.Timer,began,sentence));
        Prefs.SetString($"{Now}|{began.Chapter}|{began.Row}|{began.Offset}|{book.Id}",Place);
        Prefs.SetString($"《{book.Title}》停在{Name(ended.Chapter)}。定时从{Name(began.Chapter)}的「{sentence}」开始。",Note);
        Prefs.SetBool(true,Unasked);
        if(UIApplication.SharedApplication.ApplicationState==UIApplicationState.Active) Ask();
    }
    public static void Clear()
    {
        foreach(var key in new[]{Place,Note,Unasked}) Prefs.RemoveObject(key);
    }
    // Asked once, when the listener is back. Afterwards it waits in the reader's More menu.
    public static void Ask()
    {
        if(!Prefs.BoolForKey(Unasked) || Pending==null || UI.Top() is not RootTabController {IsViewLoaded:true} tabs || tabs.View?.Window==null) return;
        Prefs.SetBool(false,Unasked);
        var alert=UIAlertController.Create("定时已结束",Prefs.StringForKey(Note),UIAlertControllerStyle.Alert);
        alert.AddAction(UIAlertAction.Create("回到定时开始处",UIAlertActionStyle.Default,_=>tabs.BeginInvokeOnMainThread(Go)));
        alert.AddAction(UIAlertAction.Create("留在这里",UIAlertActionStyle.Cancel,null));
        tabs.PresentViewController(alert,UI.Animate,null);
    }
    public static void Go()
    {
        if(Pending is not {} place || UI.Window?.RootViewController is not RootTabController tabs) return;
        // A missing chapter or interrupted load should not consume the only way back.
        tabs.OpenPlace(place.Id,place.At);
    }
}
