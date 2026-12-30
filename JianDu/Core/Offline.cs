using System.Net;
using Microsoft.Data.Sqlite;

namespace ReadBox;

// Spaces out requests to one site, however many pages a chapter or a table of contents has.
public sealed class Pace(TimeSpan gap,TimeSpan jitter,Func<TimeSpan,CancellationToken,Task>? delay=null)
{
    readonly Func<TimeSpan,CancellationToken,Task> wait=delay??Task.Delay;
    long next;
    public async Task Wait(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        long now=Environment.TickCount64,due=Math.Max(now,next);
        next=due+(long)(gap.TotalMilliseconds+Random.Shared.NextDouble()*jitter.TotalMilliseconds);
        if(due>now) await wait(TimeSpan.FromMilliseconds(due-now),ct).ConfigureAwait(false);
    }
}
public record DownloadReport(int Saved,int Skipped,string? Stopped);
public record UpdateResult(Entry Entry,int Added,string? Problem);

public static class Offline
{
    public const int Ahead=50;
    static readonly TimeSpan[] Backoff=[TimeSpan.FromSeconds(5),TimeSpan.FromSeconds(20),TimeSpan.FromSeconds(60)];
    const int GiveUpAfter=5;
    const string Limited="书源暂时限制了访问，请过一段时间再继续。";
    static bool Refused(Exception ex)=>ex is HttpRequestException {
        StatusCode:HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden or HttpStatusCode.ServiceUnavailable};
    // A missing page or a rule that no longer matches does not improve by asking again.
    static bool Transient(Exception ex)=>Refused(ex) || ex is OperationCanceledException or IOException ||
        ex is HttpRequestException web && (web.StatusCode==null || (int)web.StatusCode.Value>=500);

    // Chapters still to fetch, in reading order. Without a starting chapter that is the whole book.
    public static int[] Missing(Book book,HashSet<int> saved,int? from=null)
    {
        int start=Math.Clamp(from??0,0,book.Chapters.Length),end=from==null?book.Chapters.Length:Math.Min(book.Chapters.Length,start+Ahead);
        return Enumerable.Range(start,end-start).Where(i=>!saved.Contains(i)).ToArray();
    }
    // One chapter at a time. A refusal or a lost connection is retried after growing pauses, then the job stops
    // instead of insisting, because insisting is what gets a reader blocked.
    public static async Task<DownloadReport> Download(Func<int?> next,Func<int,CancellationToken,Task> fetch,
        Action<int,bool> finished,Func<TimeSpan,CancellationToken,Task> delay,CancellationToken ct)
    {
        int saved=0,skipped=0,failures=0;
        while(next() is int index) {
            bool ok=false,refused=false;
            for(int attempt=0;;attempt++) {
                ct.ThrowIfCancellationRequested();
                try {
                    await fetch(index,ct);
                    ct.ThrowIfCancellationRequested();
                    ok=true;
                    break;
                } catch(Exception ex) when(!ct.IsCancellationRequested && ex is not (SqliteException or InvalidOperationException)) {
                    refused=Refused(ex);
                    // Do not retry an explicit access refusal. A series of refusals still stops the queue.
                    if(ex is HttpRequestException {StatusCode:HttpStatusCode.Forbidden} || !Transient(ex)) break;
                    if(attempt==Backoff.Length)
                        return new(saved,skipped,refused?Limited:"网络连接失败，请检查网络后继续。");
                }
                await delay(Backoff[attempt],ct);
            }
            if(ok) { saved++;failures=0; }
            else { skipped++;failures++; }
            finished(index,ok);
            if(failures==GiveUpAfter) return new(saved,skipped,refused?Limited:$"连续 {GiveUpAfter} 章无法读取，书源规则可能已失效。");
        }
        return new(saved,skipped,null);
    }

    // Only chapters added at the end are safe. Anything else would move the reading position and bookmarks.
    public static Book Merge(Book known,Book fresh)
    {
        if(known.Id!=fresh.Id || known.Source!=fresh.Source || known.Url!=fresh.Url)
            throw new InvalidDataException("书籍来源已改变，已保留本地版本。");
        if(fresh.Chapters.Length<known.Chapters.Length || known.Chapters.Where((c,i)=>fresh.Chapters[i].Url!=c.Url).Any())
            throw new InvalidDataException("目录发生重排，已保留本地版本，避免进度错位。");
        var chapters=fresh.Chapters.ToArray();
        known.Chapters.CopyTo(chapters,0);
        return fresh with {Chapters=chapters};
    }
    // A reader or player may still have in-memory paragraphs from before the update.
    public static Book Extended(Book open,Book? longer)
    {
        if(longer==null || longer.Chapters.Length<=open.Chapters.Length || open.Id!=longer.Id ||
            open.Source!=longer.Source || open.Url!=longer.Url ||
            open.Chapters.Where((c,i)=>longer.Chapters[i].Url!=c.Url).Any()) return open;
        return open with {Chapters=[..open.Chapters,..longer.Chapters.Skip(open.Chapters.Length)]};
    }

    // Different sites are asked side by side, books from the same site one after another.
    public static async Task<UpdateResult[]> CheckUpdates(IReadOnlyList<Entry> books,Func<Entry,Pace,CancellationToken,Task<int>> check,
        Action<int>? finished,CancellationToken ct,Func<Pace>? pacing=null)
    {
        var results=new UpdateResult[books.Count];
        int done=0;
        var sites=books.Select((book,index)=>(book,index)).GroupBy(x=>x.book.Source).ToArray();
        await Parallel.ForEachAsync(sites,new ParallelOptions {MaxDegreeOfParallelism=4,CancellationToken=ct},async (site,token)=>{
            var pace=pacing?.Invoke()??new Pace(TimeSpan.FromMilliseconds(600),TimeSpan.FromMilliseconds(400));
            foreach(var (book,index) in site) {
                token.ThrowIfCancellationRequested();
                try { results[index]=new(book,await check(book,pace,token).ConfigureAwait(false),null); }
                catch(Exception ex) when(!token.IsCancellationRequested) {
                    results[index]=new(book,0,ex switch {
                        OperationCanceledException=>"连接超时",
                        HttpRequestException {StatusCode:{} code}=>$"书源返回 HTTP {(int)code}",
                        HttpRequestException=>"网络连接失败",
                        _=>ex.Message
                    });
                }
                finished?.Invoke(Interlocked.Increment(ref done));
            }
        }).ConfigureAwait(false);
        return results;
    }
}
