using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ReadBox;

public record SavedBook(Book Book, string Group, Position At, long Seconds, Mark[] Marks, long? Opened=null);

[JsonSerializable(typeof(SavedBook))]
internal partial class BackupJson : JsonSerializerContext { }

public static class Backup
{
    const long TotalLimit=128L*1024*1024;
    const int BookLimit=64*1024*1024;
    public static int Write(Library db,string file)
    {
        using var zip=ZipFile.Open(file,ZipArchiveMode.Create);
        int count=0;
        long remaining=TotalLimit;
        foreach(var entry in db.Shelf()) {
            var book=db.Open(entry.Id) with {Cover=db.Cover(entry.Id)};
            var item=new SavedBook(book,entry.Group,entry.At,entry.Seconds,db.Marks(entry.Id).ToArray(),entry.LastOpened);
            var data=JsonSerializer.SerializeToUtf8Bytes(item,BackupJson.Default.SavedBook);
            if (data.Length>BookLimit || (remaining-=data.Length)<0 || count>=2000)
                throw new InvalidDataException("书架超出本版可恢复的备份容量。");
            using var stream=zip.CreateEntry($"jiandu/1/{count++}.json").Open();
            stream.Write(data);
        }
        return count;
    }

    public static List<SavedBook> Read(string path)
    {
        if (new FileInfo(path).Length>TotalLimit+1024*1024) throw new InvalidDataException("备份文件过大。");
        using var zip=ZipFile.OpenRead(path);
        var result=new List<SavedBook>();
        long remaining=TotalLimit;
        if (zip.Entries.Count is 0 or >2000) throw new InvalidDataException("请提供 ReadBox 书架备份。");
        foreach(var entry in zip.Entries) {
            if (!entry.FullName.StartsWith("jiandu/1/",StringComparison.Ordinal) ||
                entry.Length>BookLimit || (remaining-=entry.Length)<0) throw new InvalidDataException("无法识别此 ReadBox 备份。");
            using var input=entry.Open();
            var bytes=new byte[entry.Length]; input.ReadExactly(bytes);
            if(input.ReadByte()!=-1) throw new InvalidDataException("备份长度异常。");
            var data=JsonSerializer.Deserialize(bytes,BackupJson.Default.SavedBook) ?? throw new InvalidDataException("备份条目无效。");
            var book=data.Book;
            if(string.IsNullOrWhiteSpace(book.Id) || string.IsNullOrWhiteSpace(book.Title) ||
               book.Chapters.Length==0 || book.Chapters.Any(c=>string.IsNullOrWhiteSpace(c.Title) ||
                    c.Paragraphs.Any(string.IsNullOrWhiteSpace) || (c.Paragraphs.Length==0 && book.Source=="")) ||
               book.Cover?.Length>1024*1024 || book.Source==null || book.Url==null || book.Author==null ||
               data.Group==null || data.Opened is <0 or >253402300799999L || data.Seconds<0 || data.At.Chapter>=book.Chapters.Length)
                throw new InvalidDataException("书籍或进度无效。");
            Dav.Merge(new(1,[]),new(1,[new(book.Id,data.At,data.Marks)]));
            result.Add(data);
        }
        return result;
    }
}