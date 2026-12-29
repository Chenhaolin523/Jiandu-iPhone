using Microsoft.Data.Sqlite;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ReadBox;

public record Position(int Chapter, int Row, long Modified);
public record Mark(int Chapter, int Row, string Label);
public record Entry(string Id, string Title, string Author, string Group, int Count, Position At, long Seconds, byte[]? Cover, string Source, long LastOpened = 0)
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
    readonly SqliteConnection db;
    public Library(string path)
    {
        db = new(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, DefaultTimeout = 5 }.ToString());
        db.Open();
        Run("PRAGMA busy_timeout=5000");
        if(path!=":memory:") Run("PRAGMA journal_mode=WAL");
        Run("""
        CREATE TABLE IF NOT EXISTS books(id TEXT PRIMARY KEY,title TEXT,author TEXT,grp TEXT DEFAULT '',
          count INTEGER,chapter INTEGER DEFAULT 0,rownum INTEGER DEFAULT 0,modified INTEGER DEFAULT 0,
          seconds INTEGER DEFAULT 0,cover BLOB,source TEXT,body BLOB,opened INTEGER NOT NULL DEFAULT 0);
        CREATE TABLE IF NOT EXISTS chapter_text(id TEXT,idx INTEGER,url TEXT,body BLOB NOT NULL,PRIMARY KEY(id,idx));
        CREATE TABLE IF NOT EXISTS marks(id TEXT,chapter INTEGER,rownum INTEGER,label TEXT,PRIMARY KEY(id,chapter,rownum));
        CREATE TABLE IF NOT EXISTS sources(url TEXT PRIMARY KEY,json TEXT);
        CREATE TABLE IF NOT EXISTS history(id TEXT PRIMARY KEY,title TEXT NOT NULL,author TEXT NOT NULL,
          source TEXT NOT NULL,url TEXT NOT NULL,intro TEXT NOT NULL DEFAULT '',count INTEGER NOT NULL DEFAULT 0,
          chapter INTEGER NOT NULL DEFAULT 0,rownum INTEGER NOT NULL DEFAULT 0,modified INTEGER NOT NULL DEFAULT 0,
          seconds INTEGER NOT NULL DEFAULT 0,opened INTEGER NOT NULL DEFAULT 0);
        CREATE TABLE IF NOT EXISTS search_history(scope TEXT NOT NULL,term TEXT NOT NULL,modified INTEGER NOT NULL,
          PRIMARY KEY(scope,term));
        """);
        // Freeze the old progress timestamp once. Later sync and playback must not look like opens.
        bool MissingOpened(string table)=>!Rows($"PRAGMA table_info({table})",r=>r.GetString(1))
            .Contains("opened",StringComparer.OrdinalIgnoreCase);
        if(MissingOpened("books") || MissingOpened("history")) Atomic(()=>{
            foreach(string table in new[]{"books","history"}) {
                if(!MissingOpened(table)) continue;
                Run($"ALTER TABLE {table} ADD COLUMN opened INTEGER NOT NULL DEFAULT 0");
                Run($"UPDATE {table} SET opened=modified WHERE modified>0");
            }
        });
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
        cmd.ExecuteNonQuery();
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
        Run("BEGIN IMMEDIATE");
        try { body(); Run("COMMIT"); } catch { Run("ROLLBACK"); throw; }
    }
    public void Save(Book book)=>Atomic(()=>SaveCore(book));
    // Same file hash, different chapter boundaries. Match exact text, using the old
    // reading order to disambiguate repeated short paragraphs.
    public void ImportLocal(Book book)=>Atomic(()=>{
        var prior=Rows("SELECT chapter,rownum,modified FROM books WHERE id=@p0 AND source=''",
            r=>new Position(r.GetInt32(0),r.GetInt32(1),r.GetInt64(2)),book.Id).SingleOrDefault();
        if(prior==null) { SaveCore(book);return; }
        var old=Open(book.Id);
        var marks=Marks(book.Id);
        var targets=marks.Select(m=>(m.Chapter,m.Row)).Append((prior.Chapter,prior.Row)).Distinct().ToArray();
        var starts=new int[old.Chapters.Length];
        int length=0;
        for(int c=0;c<starts.Length;c++) {
            starts[c]=length;
            length+=old.Chapters[c].Paragraphs.Length+1;
        }
        var hits=new Dictionary<string,List<(int C,int R,int Order)>>();
        string Text(int c,int r)=>c>=0 && c<starts.Length && r>=0 && r<old.Chapters[c].Paragraphs.Length
            ?old.Chapters[c].Paragraphs[r]:"";
        foreach(var (c,r) in targets) hits.TryAdd(Text(c,r),[]);
        int index=0;
        for(int c=0;c<book.Chapters.Length;c++) {
            var part=book.Chapters[c];
            if(hits.TryGetValue(part.Title,out var headings)) headings.Add((c,0,index));
            index++;
            for(int r=0;r<part.Paragraphs.Length;r++,index++)
                if(hits.TryGetValue(part.Paragraphs[r],out var matches)) matches.Add((c,r,index));
        }
        (int C,int R) Locate(int c,int r) {
            int order=starts[Math.Clamp(c,0,starts.Length-1)]+1+r;
            var matches=hits[Text(c,r)];
            if(matches.Count>0) {
                var best=matches.MinBy(m=>Math.Abs(m.Order-order));
                return (best.C,best.R);
            }
            for(int i=0;i<book.Chapters.Length;i++) {
                int size=book.Chapters[i].Paragraphs.Length;
                if(order<=size || i==book.Chapters.Length-1) return (i,Math.Clamp(order-1,0,size-1));
                order-=size+1;
            }
            return (0,0);
        }
        SaveCore(book);
        if(prior.Modified!=0) {
            var pos=Locate(prior.Chapter,prior.Row);
            Move(book.Id,pos.C,pos.R);
        }
        Run("DELETE FROM marks WHERE id=@p0",book.Id);
        foreach(var m in marks) {
            var pos=Locate(m.Chapter,m.Row);
            Add(book.Id,new Mark(pos.C,pos.R,m.Label));
        }
    });
    // Old databases still carry inline text. New writes store the index and chapter bodies separately.
    void SaveCore(Book book)
    {
        if (book.Chapters.Length == 0) throw new InvalidDataException("目录为空。");
        var index=book.Chapters.Select(c=>c with { Paragraphs=[] }).ToArray();
        var data=JsonSerializer.SerializeToUtf8Bytes(book with {Cover=null,Chapters=index},ModelJson.Default.Book);
        for(int i=0;i<index.Length;i++) {
            var part=book.Chapters[i];
            if(part.Paragraphs.Length!=0) SaveChapter(book.Id,i,part);
            else if(book.Source=="") throw new InvalidDataException("本地章节为空。");
        }
        Run("DELETE FROM chapter_text WHERE id=@p0 AND idx>=@p1",book.Id,index.Length);
        Run("""
            INSERT INTO books(id,title,author,count,cover,source,body,opened)
            VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6,COALESCE((SELECT opened FROM history WHERE id=@p0),0))
            ON CONFLICT(id) DO UPDATE SET title=excluded.title,author=excluded.author,count=excluded.count,
            cover=coalesce(excluded.cover,books.cover),source=excluded.source,body=excluded.body
            """,book.Id,book.Title,book.Author,book.Chapters.Length,book.Cover,book.Source,data);
    }
    public HashSet<string> ShelfIds()=>Rows("SELECT id FROM books",r=>r.GetString(0)).ToHashSet();
    public Position? ShelfPosition(string id)=>Rows(
        "SELECT chapter,rownum,modified FROM books WHERE id=@p0",
        r=>new Position(r.GetInt32(0),r.GetInt32(1),r.GetInt64(2)),id).SingleOrDefault();
    public List<Entry> Shelf() => Rows("SELECT id,title,author,grp,count,chapter,rownum,modified,seconds,cover,source,opened FROM books ORDER BY modified DESC,title",
        r => new Entry(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetInt32(4),
            new Position(r.GetInt32(5),r.GetInt32(6),r.GetInt64(7)),r.GetInt64(8),r.IsDBNull(9)? null : (byte[])r[9],r.GetString(10),r.IsDBNull(11)? 0 : r.GetInt64(11)));
    public void SaveChapter(string id,int index,Chapter chapter)
    {
        if(chapter.Paragraphs.Length==0) throw new InvalidDataException("章节为空。");
        var data=JsonSerializer.SerializeToUtf8Bytes(chapter.Paragraphs,ModelJson.Default.StringArray);
        Run("INSERT OR REPLACE INTO chapter_text(id,idx,url,body) VALUES(@p0,@p1,@p2,@p3)",id,index,chapter.Url,data);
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
            Run("UPDATE books SET opened=@p1 WHERE id=@p0",id,now);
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
    public void RestoreHistory(Book book,HistoryItem item) => Atomic(()=> {
        if(book.Id!=item.Id || book.Source!=item.Source || book.Url!=item.Url)
            throw new InvalidDataException("书籍来源已改变，请重新搜索此书。");
        if(Rows("SELECT id FROM books WHERE id=@p0",r=>r.GetString(0),book.Id).Count!=0)
            throw new InvalidOperationException("此书已在书架中，请直接打开。");
        SaveCore(book);
        // Audio may have advanced while the updated table of contents was downloading.
        var latest=Rows("SELECT chapter,rownum,modified,seconds,opened FROM history WHERE id=@p0",
            r=>item with {At=new(r.GetInt32(0),r.GetInt32(1),r.GetInt64(2)),Seconds=r.GetInt64(3),LastOpened=r.GetInt64(4)},
            book.Id).SingleOrDefault() ?? throw new InvalidOperationException("此阅读记录已删除。");
        Set(book.Id,new(Math.Clamp(latest.At.Chapter,0,book.Chapters.Length-1),Math.Max(0,latest.At.Row),latest.At.Modified));
        Run("UPDATE books SET seconds=@p1,opened=@p2 WHERE id=@p0",book.Id,latest.Seconds,latest.LastOpened);
    });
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
        return cmd.ExecuteNonQuery()==1;
    }
    public void ClearSearchHistory(string scope) =>
        Run("DELETE FROM search_history WHERE scope=@p0",scope);
    public void Add(string id,Mark m) => Run("INSERT OR IGNORE INTO marks VALUES(@p0,@p1,@p2,@p3)",id,m.Chapter,m.Row,m.Label);
    public void Remove(string id,Mark m) => Run("DELETE FROM marks WHERE id=@p0 AND chapter=@p1 AND rownum=@p2",id,m.Chapter,m.Row);
    public List<Mark> Marks(string id) => Rows("SELECT chapter,rownum,label FROM marks WHERE id=@p0 ORDER BY chapter,rownum",
        r=>new Mark(r.GetInt32(0),r.GetInt32(1),r.GetString(2)),id);
    public void Delete(string id) => Atomic(()=> {
        Run("DELETE FROM marks WHERE id=@p0",id);
        Run("DELETE FROM chapter_text WHERE id=@p0",id);
        Run("DELETE FROM books WHERE id=@p0",id);
    });
    public List<Source> Sources() => Rows("SELECT json FROM sources ORDER BY url",r=>Source.Parse(r.GetString(0)).Single());
    public void SaveSources(IEnumerable<Source> sources) => Atomic(()=> {
        foreach (var src in sources) Run("INSERT OR REPLACE INTO sources VALUES(@p0,@p1)",src.Url,src.Json);
    });
    public int RemoveInvalidSources(IEnumerable<SourceCheck> checks) =>
        RemoveCheckedSources(checks.Where(x=>x.Status==SourceStatus.Invalid && x.Source.Enabled));
    public int RemoveCheckedSources(IEnumerable<SourceCheck> checks)
    {
        int removed=0;
        Atomic(()=>{
            foreach(var item in checks) {
                using var delete=Command("DELETE FROM sources WHERE url=@p0 AND json=@p1",item.Source.Url,item.Source.Json);
                removed+=delete.ExecuteNonQuery();
            }
        });
        return removed;
    }
    public void RemoveSource(string url) => Run("DELETE FROM sources WHERE url=@p0",url);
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
                SaveCore(item.Book);
                Group(id,item.Group);
                Set(id,item.At);
                Run("UPDATE books SET opened=@p1,seconds=@p2 WHERE id=@p0",id,item.Opened??item.At.Modified,item.Seconds);
                foreach(var mark in item.Marks) Add(id,mark);
                added++;
            }
        });
        return added;
    }
    public void Dispose() => db.Dispose();
}