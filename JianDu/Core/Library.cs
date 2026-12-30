using Microsoft.Data.Sqlite;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ReadBox;

public record Position(int Chapter, int Row, long Modified);
public record Mark(int Chapter, int Row, string Label);
// How a place got into the jump history. Left and Read are places the reader came from, the others are destinations.
public enum JumpKind { Left, Read, Contents, Bookmark, Search, Paragraph, Timer }
public record JumpRecord(long Key, JumpKind Kind, int Chapter, int Row, int Offset, string Text, long At);
public record Entry(string Id, string Title, string Author, string Group, int Count, Position At, long Seconds, string Source, long LastOpened = 0,
    int Fresh = 0)
{
    public bool Matches(string query)=>Title.Contains(query,StringComparison.OrdinalIgnoreCase) ||
        Author.Contains(query,StringComparison.OrdinalIgnoreCase);
}
public record HistoryItem(string Id, string Title, string Author, string Source, string Url, string Intro, int Count, Position At, long Seconds, long LastOpened = 0);
public record Progress(string Id, Position At, Mark[] Marks);
public record Snapshot(int Version, Progress[] Books);
[JsonSerializable(typeof(Book))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(Snapshot))]
internal partial class ModelJson : JsonSerializerContext { }

public sealed class Library : IDisposable
{
    // Every connection in the app shares one database file. Writers queue here instead of failing with SQLITE_BUSY.
    static readonly object writing=new();
    readonly SqliteConnection db;
    List<Source>? sourceCache;
    // Pass prepared for extra connections. The first one has already created or upgraded the tables.
    public Library(string path,bool prepared=false)
    {
        db = new(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, DefaultTimeout = 5 }.ToString());
        db.Open();
        using(var timeout=Command("PRAGMA busy_timeout=5000")) timeout.ExecuteNonQuery();
        if(prepared) return;
        if(path!=":memory:") Run("PRAGMA journal_mode=WAL");
        Run("""
        CREATE TABLE IF NOT EXISTS books(id TEXT PRIMARY KEY,title TEXT,author TEXT,grp TEXT DEFAULT '',
          count INTEGER,chapter INTEGER DEFAULT 0,rownum INTEGER DEFAULT 0,modified INTEGER DEFAULT 0,
          seconds INTEGER DEFAULT 0,cover BLOB,source TEXT,body BLOB,opened INTEGER NOT NULL DEFAULT 0,
          added INTEGER NOT NULL DEFAULT 0,fresh INTEGER NOT NULL DEFAULT 0);
        CREATE TABLE IF NOT EXISTS chapter_text(id TEXT,idx INTEGER,url TEXT,body BLOB NOT NULL,PRIMARY KEY(id,idx));
        CREATE TABLE IF NOT EXISTS marks(id TEXT,chapter INTEGER,rownum INTEGER,label TEXT,PRIMARY KEY(id,chapter,rownum));
        CREATE TABLE IF NOT EXISTS sources(url TEXT PRIMARY KEY,json TEXT);
        CREATE TABLE IF NOT EXISTS history(id TEXT PRIMARY KEY,title TEXT NOT NULL,author TEXT NOT NULL,
          source TEXT NOT NULL,url TEXT NOT NULL,intro TEXT NOT NULL DEFAULT '',count INTEGER NOT NULL DEFAULT 0,
          chapter INTEGER NOT NULL DEFAULT 0,rownum INTEGER NOT NULL DEFAULT 0,modified INTEGER NOT NULL DEFAULT 0,
          seconds INTEGER NOT NULL DEFAULT 0,opened INTEGER NOT NULL DEFAULT 0);
        CREATE TABLE IF NOT EXISTS search_history(scope TEXT NOT NULL,term TEXT NOT NULL,modified INTEGER NOT NULL,
          PRIMARY KEY(scope,term));
        CREATE TABLE IF NOT EXISTS jumps(seq INTEGER PRIMARY KEY AUTOINCREMENT,id TEXT NOT NULL,kind INTEGER NOT NULL,
          chapter INTEGER NOT NULL,rownum INTEGER NOT NULL,off INTEGER NOT NULL,label TEXT NOT NULL,at INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS jumps_book ON jumps(id,seq);
        DELETE FROM jumps WHERE id NOT IN (SELECT id FROM books);
        """);
        bool Missing(string table,string column)=>!Rows($"PRAGMA table_info({table})",r=>r.GetString(1))
            .Contains(column,StringComparer.OrdinalIgnoreCase);
        // Freeze the old progress timestamp once. Later sync and playback must not look like opens.
        if(Missing("books","opened") || Missing("history","opened")) Atomic(()=>{
            foreach(string table in new[]{"books","history"}) {
                if(!Missing(table,"opened")) continue;
                Run($"ALTER TABLE {table} ADD COLUMN opened INTEGER NOT NULL DEFAULT 0");
                Run($"UPDATE {table} SET opened=modified WHERE modified>0");
            }
        });
        // Only books imported from now on have an arrival time. Existing ones keep their order.
        if(Missing("books","added")) Run("ALTER TABLE books ADD COLUMN added INTEGER NOT NULL DEFAULT 0");
        // Chapters found by an update check since the book was last opened.
        if(Missing("books","fresh")) Run("ALTER TABLE books ADD COLUMN fresh INTEGER NOT NULL DEFAULT 0");
    }

    SqliteCommand Command(string sql, params object?[] args)
    {
        var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        for (int i = 0; i < args.Length; i++) cmd.Parameters.AddWithValue("@p" + i, args[i] ?? DBNull.Value);
        return cmd;
    }
    void Run(string sql, params object?[] args)
    {
        using var cmd = Command(sql, args);
        lock(writing) cmd.ExecuteNonQuery();
    }
    List<T> Rows<T>(string sql, Func<SqliteDataReader,T> map, params object[] args)
    {
        using var cmd = Command(sql, args);
        using var r = cmd.ExecuteReader();
        var result = new List<T>();
        while (r.Read()) result.Add(map(r));
        return result;
    }
    void Atomic(Action body)
    {
        lock(writing) {
            Run("BEGIN IMMEDIATE");
            try { body(); Run("COMMIT"); } catch { Run("ROLLBACK"); throw; }
        }
    }
    // Serialising a long book takes far longer than writing it, so it happens before the transaction.
    public void Save(Book book)
    {
        var ready=Prepare(book);
        Atomic(()=>SaveCore(ready));
    }
    // Same file hash, different paragraph or chapter boundaries. Match exact text, then a paragraph that
    // now contains it, using the distance in characters to disambiguate repeated lines.
    public void ImportLocal(Book book)
    {
        var ready=Prepare(book);
        Atomic(()=>{
            var prior=Rows("SELECT chapter,rownum,modified FROM books WHERE id=@p0 AND source=''",
                r=>new Position(r.GetInt32(0),r.GetInt32(1),r.GetInt64(2)),book.Id).SingleOrDefault();
            if(prior==null) { SaveCore(ready);return; }
            var old=Open(book.Id);
            var marks=Marks(book.Id);
            var jumps=Jumps(book.Id);
            (int C,int R) Locate(int c,int r) {
                long at=0;
                c=Math.Clamp(c,0,old.Chapters.Length-1);
                for(int i=0;i<c;i++) at+=Length(old.Chapters[i]);
                var lines=old.Chapters[c].Paragraphs;
                r=Math.Clamp(r,0,Math.Max(0,lines.Length-1));
                at+=old.Chapters[c].Title.Length;
                for(int i=0;i<r;i++) at+=lines[i].Length;
                string text=lines.Length==0?"":lines[r];
                return Find(book,text,at,(line,wanted)=>line==wanted)
                    ?? (text.Length<4?null:Find(book,text,at,(line,wanted)=>line.Length>wanted.Length && line.Contains(wanted)))
                    ?? Nearest(book,at);
            }
            SaveCore(ready);
            if(prior.Modified!=0) {
                var pos=Locate(prior.Chapter,prior.Row);
                // Rebuilding the index is not a new reading event. Preserve the clock used by WebDAV.
                Set(book.Id,new Position(pos.C,pos.R,prior.Modified));
            }
            Run("DELETE FROM marks WHERE id=@p0",book.Id);
            foreach(var m in marks) {
                var pos=Locate(m.Chapter,m.Row);
                Add(book.Id,new Mark(pos.C,pos.R,m.Label));
            }
            foreach(var jump in jumps) {
                var pos=Locate(jump.Chapter,jump.Row);
                string text=jump.Text.TrimEnd('…');
                int at=text==""?-1:book.Chapters[pos.C].Paragraphs[pos.R].IndexOf(text,StringComparison.Ordinal);
                Run("UPDATE jumps SET chapter=@p1,rownum=@p2,off=@p3 WHERE seq=@p0",jump.Key,pos.C,pos.R,Math.Max(0,at));
            }
        });
    }
    static long Length(Chapter chapter)
    {
        long n=chapter.Title.Length;
        foreach(var line in chapter.Paragraphs) n+=line.Length;
        return n;
    }
    static (int C,int R)? Find(Book book,string text,long at,Func<string,string,bool> same)
    {
        if(text.Length==0) return null;
        (int C,int R)? best=null;
        long distance=long.MaxValue,start=0;
        void Try(int c,int r) {
            long gap=Math.Abs(start-at);
            if(gap<distance) {distance=gap;best=(c,r);}
        }
        for(int c=0;c<book.Chapters.Length;c++) {
            var part=book.Chapters[c];
            if(same(part.Title,text)) Try(c,0);
            start+=part.Title.Length;
            for(int r=0;r<part.Paragraphs.Length;r++) {
                if(same(part.Paragraphs[r],text)) Try(c,r);
                start+=part.Paragraphs[r].Length;
            }
        }
        return best;
    }
    static (int C,int R) Nearest(Book book,long at)
    {
        long start=0;
        for(int c=0;c<book.Chapters.Length;c++) {
            var part=book.Chapters[c];
            start+=part.Title.Length;
            for(int r=0;r<part.Paragraphs.Length;r++) {
                start+=part.Paragraphs[r].Length;
                if(start>at) return (c,r);
            }
        }
        return (book.Chapters.Length-1,Math.Max(0,book.Chapters[^1].Paragraphs.Length-1));
    }
    sealed record Prepared(Book Book,byte[] Index,(int Position,string Url,byte[] Data)[] Parts);
    static byte[] Encode(Chapter chapter)
    {
        if(chapter.Paragraphs.Length==0) throw new InvalidDataException("章节为空。");
        return JsonSerializer.SerializeToUtf8Bytes(chapter.Paragraphs,ModelJson.Default.StringArray);
    }
    // Old databases still carry inline text. New writes store the index and chapter bodies separately.
    static Prepared Prepare(Book book)
    {
        if (book.Chapters.Length == 0) throw new InvalidDataException("目录为空。");
        if(book.Source=="" && book.Chapters.Any(c=>c.Paragraphs.Length==0)) throw new InvalidDataException("本地章节为空。");
        var index=book.Chapters.Select(c=>c with { Paragraphs=[] }).ToArray();
        return new(book,JsonSerializer.SerializeToUtf8Bytes(book with {Cover=null,Chapters=index},ModelJson.Default.Book),
            book.Chapters.Select((c,i)=>(Position:i,Part:c)).Where(x=>x.Part.Paragraphs.Length!=0)
                .Select(x=>(x.Position,x.Part.Url,Encode(x.Part))).ToArray());
    }
    void SaveCore(Prepared ready)
    {
        var book=ready.Book;
        foreach(var (position,url,data) in ready.Parts) StoreChapter(book.Id,position,url,data);
        Run("DELETE FROM chapter_text WHERE id=@p0 AND idx>=@p1",book.Id,book.Chapters.Length);
        Run("""
            INSERT INTO books(id,title,author,count,cover,source,body,opened,added)
            VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6,COALESCE((SELECT opened FROM history WHERE id=@p0),0),@p7)
            ON CONFLICT(id) DO UPDATE SET title=excluded.title,author=excluded.author,count=excluded.count,
            cover=coalesce(excluded.cover,books.cover),source=excluded.source,body=excluded.body
            """,book.Id,book.Title,book.Author,book.Chapters.Length,book.Cover,book.Source,ready.Index,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }
    public HashSet<string> ShelfIds()=>Rows("SELECT id FROM books",r=>r.GetString(0)).ToHashSet();
    public Position? ShelfPosition(string id)=>Rows(
        "SELECT chapter,rownum,modified FROM books WHERE id=@p0",
        r=>new Position(r.GetInt32(0),r.GetInt32(1),r.GetInt64(2)),id).SingleOrDefault();
    // Covers can be a megabyte each. Lists ask for one with Cover when a row becomes visible.
    const string EntryColumns="id,title,author,grp,count,chapter,rownum,modified,seconds,source,opened,fresh";
    static Entry ReadEntry(SqliteDataReader r)=>new(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetInt32(4),
        new Position(r.GetInt32(5),r.GetInt32(6),r.GetInt64(7)),r.GetInt64(8),r.GetString(9),r.IsDBNull(10)? 0 : r.GetInt64(10),r.GetInt32(11));
    // Last opened, read or added first.
    public List<Entry> Shelf() => Rows($"SELECT {EntryColumns} FROM books ORDER BY max(opened,modified,added) DESC,title",ReadEntry);
    public Entry? FindEntry(string id) => Rows($"SELECT {EntryColumns} FROM books WHERE id=@p0",ReadEntry,id).SingleOrDefault();
    public byte[]? Cover(string id) => Rows("SELECT cover FROM books WHERE id=@p0 AND cover IS NOT NULL",r=>(byte[])r[0],id).SingleOrDefault();
    void StoreChapter(string id,int index,string url,byte[] data) =>
        Run("INSERT OR REPLACE INTO chapter_text(id,idx,url,body) VALUES(@p0,@p1,@p2,@p3)",id,index,url,data);
    public void SaveChapter(string id,int index,Chapter chapter) => StoreChapter(id,index,chapter.Url,Encode(chapter));
    // A download may outlive the book. Its last chapter must not come back after the book was removed.
    public bool SaveDownloaded(string id,int index,Chapter chapter)
    {
        using var cmd=Command("""
            INSERT OR REPLACE INTO chapter_text(id,idx,url,body)
            SELECT @p0,@p1,@p2,@p3 WHERE EXISTS(SELECT 1 FROM books WHERE id=@p0 AND @p1>=0 AND @p1<count)
            """,id,index,chapter.Url,Encode(chapter));
        lock(writing) return cmd.ExecuteNonQuery()==1;
    }
    public HashSet<int> Downloaded(Book book)=>Rows("SELECT idx,url FROM chapter_text WHERE id=@p0",r=>(Index:r.GetInt32(0),Url:r.GetString(1)),book.Id)
        .Where(x=>x.Index>=0 && x.Index<book.Chapters.Length && book.Chapters[x.Index].Url==x.Url).Select(x=>x.Index).ToHashSet();
    // Saves a longer table of contents, unless the book left the shelf while it was being fetched.
    public int? SaveUpdate(Book book,bool markNew)
    {
        int? added=null;
        Atomic(()=>{
            // A manual and a shelf-wide refresh can finish in either order. Recheck the
            // current index under the write lock, including the URL of every existing chapter.
            if(ShelfPosition(book.Id)==null) return;
            var current=Open(book.Id,false);
            var merged=Offline.Merge(current,book);
            added=merged.Chapters.Length-current.Chapters.Length;
            if(added==0) return;
            SaveCore(Prepare(merged));
            if(markNew) Run("UPDATE books SET fresh=fresh+@p1 WHERE id=@p0",book.Id,added.Value);
        });
        return added;
    }
    public string[]? ReadChapter(string id,int index,string url)=>Rows(
        "SELECT body FROM chapter_text WHERE id=@p0 AND idx=@p1 AND url=@p2",
        r=>JsonSerializer.Deserialize((byte[])r[0],ModelJson.Default.StringArray),id,index,url).SingleOrDefault();
    public Book Open(string id,bool includeText=true)
    {
        var book=Rows("SELECT body FROM books WHERE id=@p0",
            r=>JsonSerializer.Deserialize((byte[])r[0],ModelJson.Default.Book)!,id).Single();
        if(includeText) Rows("SELECT idx,url,body FROM chapter_text WHERE id=@p0",r=>{
            int i=r.GetInt32(0);
            if(i>=0 && i<book.Chapters.Length && book.Chapters[i].Url==r.GetString(1))
                book.Chapters[i]=book.Chapters[i] with {Paragraphs=JsonSerializer.Deserialize((byte[])r[2],ModelJson.Default.StringArray)!};
            return i;
        },id);
        return book;
    }
    public void Group(string id,string group) => Run("UPDATE books SET grp=@p1 WHERE id=@p0",id,group.Trim());
    public void Move(string id,int chapter,int row) => Set(id,new(chapter,row,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
    void Set(string id, Position p)
    {
        Run("UPDATE books SET chapter=@p1,rownum=@p2,modified=@p3 WHERE id=@p0",id,p.Chapter,p.Row,p.Modified);
        Run("UPDATE history SET chapter=@p1,rownum=@p2,modified=@p3 WHERE id=@p0",id,p.Chapter,p.Row,p.Modified);
    }
    public void Count(string id,long seconds)
    {
        long delta=Math.Max(0,seconds);
        Run("UPDATE books SET seconds=seconds+@p1 WHERE id=@p0",id,delta);
        Run("UPDATE history SET seconds=seconds+@p1 WHERE id=@p0",id,delta);
    }
    public void MarkOpened(string id,long? timestampMs=null)
    {
        long now=timestampMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Atomic(()=>{
            Run("UPDATE books SET opened=@p1,fresh=0 WHERE id=@p0",id,now);
            Run("UPDATE history SET opened=@p1 WHERE id=@p0",id,now);
        });
    }
    public void RecordHistory(Book book,int chapter,int row,long openedAt=0)
    {
        if(string.IsNullOrWhiteSpace(book.Source) || string.IsNullOrWhiteSpace(book.Url)) return;
        long now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var saved=Rows("SELECT seconds,opened FROM books WHERE id=@p0",
            r=>(Seconds:r.GetInt64(0),Opened:r.GetInt64(1)),book.Id).SingleOrDefault();
        // A preview can be read before there is a shelf entry. Only MarkOpened changes an existing timestamp.
        long openedStamp=saved.Opened>0?saved.Opened:(openedAt>0?openedAt:now);
        Run("""
            INSERT INTO history(id,title,author,source,url,intro,count,chapter,rownum,modified,seconds,opened)
            VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6,@p7,@p8,@p9,@p10,@p11)
            ON CONFLICT(id) DO UPDATE SET title=excluded.title,author=excluded.author,source=excluded.source,
            url=excluded.url,intro=excluded.intro,count=excluded.count,chapter=excluded.chapter,
            rownum=excluded.rownum,modified=excluded.modified,seconds=max(history.seconds,excluded.seconds),
            opened=CASE WHEN history.opened>0 THEN history.opened ELSE excluded.opened END
            """,book.Id,book.Title,book.Author,book.Source,book.Url,book.Intro,book.Chapters.Length,
            Math.Max(0,chapter),Math.Max(0,row),now,saved.Seconds,openedStamp);
    }
    public List<HistoryItem> History() => Rows(
        "SELECT id,title,author,source,url,intro,count,chapter,rownum,modified,seconds,opened FROM history ORDER BY opened DESC,title,id",
        r=>new HistoryItem(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),
            r.GetString(5),r.GetInt32(6),new Position(r.GetInt32(7),r.GetInt32(8),r.GetInt64(9)),r.GetInt64(10),r.IsDBNull(11)?0:r.GetInt64(11)));
    public void RestoreHistory(Book book,HistoryItem item)
    {
        var ready=Prepare(book);
        Atomic(()=>RestoreCore(ready,item));
    }
    void RestoreCore(Prepared ready,HistoryItem item)
    {
        var book=ready.Book;
        if(book.Id!=item.Id || book.Source!=item.Source || book.Url!=item.Url)
            throw new InvalidDataException("书籍来源已改变，请重新搜索此书。");
        if(Rows("SELECT id FROM books WHERE id=@p0",r=>r.GetString(0),book.Id).Count!=0)
            throw new InvalidOperationException("此书已在书架中，请直接打开。");
        SaveCore(ready);
        // Audio may have advanced while the updated table of contents was downloading.
        var latest=Rows("SELECT chapter,rownum,modified,seconds,opened FROM history WHERE id=@p0",
            r=>item with {At=new(r.GetInt32(0),r.GetInt32(1),r.GetInt64(2)),Seconds=r.GetInt64(3),LastOpened=r.GetInt64(4)},
            book.Id).SingleOrDefault() ?? throw new InvalidOperationException("此阅读记录已删除。");
        Set(book.Id,new(Math.Clamp(latest.At.Chapter,0,book.Chapters.Length-1),Math.Max(0,latest.At.Row),latest.At.Modified));
        Run("UPDATE books SET seconds=@p1,opened=@p2 WHERE id=@p0",book.Id,latest.Seconds,latest.LastOpened);
    }
    public void DeleteHistory(string id) => Run("DELETE FROM history WHERE id=@p0",id);
    public List<string> SearchHistory(string scope,int limit=50) => Rows(
        "SELECT term FROM search_history WHERE scope=@p0 ORDER BY modified DESC,rowid DESC LIMIT @p1",
        r=>r.GetString(0),scope,Math.Max(1,limit));
    public void AddSearchHistory(string scope,string term)
    {
        string clean=term.Trim();
        if(clean.Length==0) return;
        Atomic(()=>{
            long now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long latest=Rows("SELECT COALESCE(MAX(modified),0) FROM search_history WHERE scope=@p0",r=>r.GetInt64(0),scope).SingleOrDefault();
            long stamp=Math.Max(now,latest+1);
            Run("""
                INSERT INTO search_history(scope,term,modified) VALUES(@p0,@p1,@p2)
                ON CONFLICT(scope,term) DO UPDATE SET modified=excluded.modified
                """,scope,clean,stamp);
            Run("""
                DELETE FROM search_history WHERE scope=@p0 AND term NOT IN (
                    SELECT term FROM search_history WHERE scope=@p0 ORDER BY modified DESC,rowid DESC LIMIT 50
                )
                """,scope);
        });
    }
    public bool DeleteSearchHistory(string scope,string term)
    {
        using var cmd=Command("DELETE FROM search_history WHERE scope=@p0 AND term=@p1",scope,term);
        lock(writing) return cmd.ExecuteNonQuery()==1;
    }
    public void ClearSearchHistory(string scope) =>
        Run("DELETE FROM search_history WHERE scope=@p0",scope);
    public void Add(string id,Mark m) => Run("INSERT OR IGNORE INTO marks VALUES(@p0,@p1,@p2,@p3)",id,m.Chapter,m.Row,m.Label);
    public void Remove(string id,Mark m) => Run("DELETE FROM marks WHERE id=@p0 AND chapter=@p1 AND rownum=@p2",id,m.Chapter,m.Row);
    public List<Mark> Marks(string id) => Rows("SELECT chapter,rownum,label FROM marks WHERE id=@p0 ORDER BY chapter,rownum",
        r=>new Mark(r.GetInt32(0),r.GetInt32(1),r.GetString(2)),id);
    public const int JumpLimit=20;
    // Newest first.
    public List<JumpRecord> Jumps(string id) => Rows("SELECT seq,kind,chapter,rownum,off,label,at FROM jumps WHERE id=@p0 ORDER BY seq DESC",
        r=>new JumpRecord(r.GetInt64(0),(JumpKind)r.GetInt32(1),r.GetInt32(2),r.GetInt32(3),r.GetInt32(4),r.GetString(5),r.GetInt64(6)),id);
    public void AddJump(string id,JumpKind kind,Cursor place,string text) => Atomic(()=>{
        var known=Jumps(id);
        bool Same(JumpRecord x)=>x.Chapter==place.Chapter && x.Row==place.Row && x.Offset==place.Offset;
        if(kind==JumpKind.Left) {
            // Closing the book again and again keeps one record, not twenty.
            if(known.Count>0 && known[0].Kind==JumpKind.Left) {
                Run("DELETE FROM jumps WHERE seq=@p0",known[0].Key);
                known.RemoveAt(0);
            }
            if(known.Count>0 && Same(known[0])) return;
        } else if(kind==JumpKind.Read) {
            // The way back is already in the list.
            if(known.Any(Same)) return;
        } else {
            // Repeating a jump moves its record to the top.
            foreach(var old in known.Where(x=>x.Kind==kind && Same(x))) Run("DELETE FROM jumps WHERE seq=@p0",old.Key);
        }
        Run("INSERT INTO jumps(id,kind,chapter,rownum,off,label,at) VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6)",
            id,(int)kind,place.Chapter,place.Row,place.Offset,text,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        Run("DELETE FROM jumps WHERE id=@p0 AND seq NOT IN (SELECT seq FROM jumps WHERE id=@p0 ORDER BY seq DESC LIMIT @p1)",id,JumpLimit);
    });
    public void DeleteJump(long key) => Run("DELETE FROM jumps WHERE seq=@p0",key);
    public void ClearJumps(string id) => Run("DELETE FROM jumps WHERE id=@p0",id);
    public void Delete(string id) => Atomic(()=> {
        Run("DELETE FROM jumps WHERE id=@p0",id);
        Run("DELETE FROM marks WHERE id=@p0",id);
        Run("DELETE FROM chapter_text WHERE id=@p0",id);
        Run("DELETE FROM books WHERE id=@p0",id);
    });
    // Book sources are only written through the main connection, which owns this cache.
    public List<Source> Sources() => (sourceCache??=Rows("SELECT json FROM sources ORDER BY url",r=>Source.Parse(r.GetString(0)).Single())).ToList();
    public Source? FindSource(string url) => sourceCache is {} known ? known.Find(s=>s.Url==url)
        : Rows("SELECT json FROM sources WHERE url=@p0",r=>Source.Parse(r.GetString(0)).Single(),url).SingleOrDefault();
    public void SaveSources(IEnumerable<Source> sources)
    {
        sourceCache=null;
        Atomic(()=> {
            foreach (var src in sources) Run("INSERT OR REPLACE INTO sources VALUES(@p0,@p1)",src.Url,src.Json);
        });
    }
    public int RemoveInvalidSources(IEnumerable<SourceCheck> checks) =>
        RemoveCheckedSources(checks.Where(x=>x.Status==SourceStatus.Invalid && x.Source.Enabled));
    public int RemoveCheckedSources(IEnumerable<SourceCheck> checks)
    {
        int removed=0;
        sourceCache=null;
        Atomic(()=>{
            foreach(var item in checks) {
                using var delete=Command("DELETE FROM sources WHERE url=@p0 AND json=@p1",item.Source.Url,item.Source.Json);
                removed+=delete.ExecuteNonQuery();
            }
        });
        return removed;
    }
    public void RemoveSource(string url)
    {
        sourceCache=null;
        Run("DELETE FROM sources WHERE url=@p0",url);
    }
    public Snapshot Export() => new(1,Shelf().Select(x=>new Progress(x.Id,x.At,Marks(x.Id).ToArray())).ToArray());
    public void Apply(Snapshot snapshot)
    {
        var shelf = Shelf().ToDictionary(x=>x.Id);
        Atomic(()=> {
            foreach (var p in snapshot.Books) {
                if (!shelf.TryGetValue(p.Id,out var entry)) continue;
                if (p.At.Modified > entry.At.Modified && p.At.Chapter < entry.Count) Set(p.Id,p.At);
                foreach (var mark in p.Marks.Where(m=>m.Chapter < entry.Count)) Add(p.Id,mark);
            }
        });
    }
    public int Restore(IEnumerable<SavedBook> items)
    {
        var ids=Shelf().Select(e=>e.Id).ToHashSet();
        int added=0;
        Atomic(()=> {
            foreach(var item in items) {
                string id=item.Book.Id;
                if(!ids.Add(id)) continue;
                SaveCore(Prepare(item.Book));
                Group(id,item.Group);
                Set(id,item.At);
                long opened=item.Opened??item.At.Modified;
                Run("UPDATE books SET opened=@p1,seconds=@p2,added=@p1 WHERE id=@p0",id,opened,item.Seconds);
                foreach(var mark in item.Marks) Add(id,mark);
                added++;
            }
        });
        return added;
    }
    public void Dispose() => db.Dispose();
}