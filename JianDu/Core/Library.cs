using Microsoft.Data.Sqlite;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ReadBox;

public record Position(int Chapter, int Row, long Modified);
public record Mark(int Chapter, int Row, string Label);
public record Entry(string Id, string Title, string Author, string Group, int Count, Position At, long Seconds, byte[]? Cover, string Source);
public record Progress(string Id, Position At, Mark[] Marks);
public record Snapshot(int Version, Progress[] Books);
[JsonSerializable(typeof(Book))]
[JsonSerializable(typeof(Snapshot))]
internal partial class ModelJson : JsonSerializerContext { }

public sealed class Library : IDisposable
{
    readonly SqliteConnection db;
    public Library(string path)
    {
        db = new(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        Run("""
        CREATE TABLE IF NOT EXISTS books(id TEXT PRIMARY KEY,title TEXT,author TEXT,grp TEXT DEFAULT '',
          count INTEGER,chapter INTEGER DEFAULT 0,rownum INTEGER DEFAULT 0,modified INTEGER DEFAULT 0,
          seconds INTEGER DEFAULT 0,cover BLOB,source TEXT,body BLOB);
        CREATE TABLE IF NOT EXISTS marks(id TEXT,chapter INTEGER,rownum INTEGER,label TEXT,PRIMARY KEY(id,chapter,rownum));
        CREATE TABLE IF NOT EXISTS sources(url TEXT PRIMARY KEY,json TEXT);
        """);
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
    public void Save(Book book)
    {
        if (book.Chapters.Length == 0) throw new InvalidDataException("目录为空。");
        var data = JsonSerializer.SerializeToUtf8Bytes(book with { Cover = null }, ModelJson.Default.Book);
        Run("""
            INSERT INTO books(id,title,author,count,cover,source,body) VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6)
            ON CONFLICT(id) DO UPDATE SET title=excluded.title,author=excluded.author,count=excluded.count,
            cover=coalesce(excluded.cover,books.cover),source=excluded.source,body=excluded.body
            """,book.Id,book.Title,book.Author,book.Chapters.Length,book.Cover,book.Source,data);
    }
    public List<Entry> Shelf() => Rows("SELECT id,title,author,grp,count,chapter,rownum,modified,seconds,cover,source FROM books ORDER BY modified DESC,title",
        r => new Entry(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetInt32(4),
            new Position(r.GetInt32(5),r.GetInt32(6),r.GetInt64(7)),r.GetInt64(8),r.IsDBNull(9)? null : (byte[])r[9],r.GetString(10)));
    public Book Open(string id) => Rows("SELECT body FROM books WHERE id=@p0",
        r => JsonSerializer.Deserialize((byte[])r[0], ModelJson.Default.Book)!,id).Single();
    public void Group(string id,string group) => Run("UPDATE books SET grp=@p1 WHERE id=@p0",id,group.Trim());
    public void Move(string id,int chapter,int row) => Set(id,new(chapter,row,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
    void Set(string id, Position p) => Run("UPDATE books SET chapter=@p1,rownum=@p2,modified=@p3 WHERE id=@p0",id,p.Chapter,p.Row,p.Modified);
    public void Count(string id,long seconds) => Run("UPDATE books SET seconds=seconds+@p1 WHERE id=@p0",id,Math.Max(0,seconds));
    public void Add(string id,Mark m) => Run("INSERT OR IGNORE INTO marks VALUES(@p0,@p1,@p2,@p3)",id,m.Chapter,m.Row,m.Label);
    public void Remove(string id,Mark m) => Run("DELETE FROM marks WHERE id=@p0 AND chapter=@p1 AND rownum=@p2",id,m.Chapter,m.Row);
    public List<Mark> Marks(string id) => Rows("SELECT chapter,rownum,label FROM marks WHERE id=@p0 ORDER BY chapter,rownum",
        r=>new Mark(r.GetInt32(0),r.GetInt32(1),r.GetString(2)),id);
    public void Delete(string id) => Atomic(()=> {
        Run("DELETE FROM marks WHERE id=@p0",id);
        Run("DELETE FROM books WHERE id=@p0",id);
    });
    public List<Source> Sources() => Rows("SELECT json FROM sources ORDER BY url",r=>Source.Parse(r.GetString(0)).Single());
    public void SaveSources(IEnumerable<Source> sources) => Atomic(()=> {
        foreach (var src in sources) Run("INSERT OR REPLACE INTO sources VALUES(@p0,@p1)",src.Url,src.Json);
    });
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
                Save(item.Book);
                Group(id,item.Group);
                Set(id,item.At);
                Count(id,item.Seconds);
                foreach(var mark in item.Marks) Add(id,mark);
                added++;
            }
        });
        return added;
    }
    public void Dispose() => db.Dispose();
}
