using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using AngleSharp.Html.Parser;
using AngleSharp.Dom;

namespace ReadBox;

public record Chapter(string Title, string[] Paragraphs, string Url = "");
public record Book(string Id, string Title, string Author, Chapter[] Chapters,
                   string Source = "", string Url = "", byte[]? Cover = null)
{
    public static string Key(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    public static Book Sample => new("demo1", "岛上来信", "ReadBox 示例", [
        new("第一章 早班船", ["六点一刻，船还没来，码头的小店已经开门了。",
            "店主在门边摆了两把椅子。一把给自己，另一把留给每天来听天气预报的邮递员。",
            "今天邮递员带来一封信。信封上只写了五个字，寄给守灯人。"]),
        new("第二章 回信", ["傍晚，邮递员再来时，椅子上放着一只空信封。",
            "他把信封翻过来，背面画了一张海图。沿着蓝色的虚线，铅笔尖停在码头。",
            "远处的灯亮了两下。他也打开手电，朝海面闪了两下。"])]);
}

public static class Import
{
    const int MaxFile = 24 * 1024 * 1024;
    public static Book Read(string path)
    {
        if (new FileInfo(path).Length > MaxFile) throw new InvalidDataException("目前支持 24 MB 以内的书籍。");
        using var file = File.OpenRead(path);
        var id = Convert.ToHexString(SHA256.HashData(file));
        file.Position = 0;
        var name = Path.GetFileNameWithoutExtension(path);
        if (Path.GetExtension(path).Equals(".epub", StringComparison.OrdinalIgnoreCase))
            return Epub(file, id, name);
        var bytes = File.ReadAllBytes(path);
        string text;
        try {
            using var reader = new StreamReader(new MemoryStream(bytes), new UTF8Encoding(false, true), true);
            text = reader.ReadToEnd();
        } catch (DecoderFallbackException) {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            text = Encoding.GetEncoding(54936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback).GetString(bytes);
        }
        return Txt(id, name, text);
    }

    public static Book Txt(string id, string name, string text)
    {
        var chapters = new List<Chapter>();
        var lines = new List<string>();
        string title = "正文";
        void Save()
        {
            if (lines.Count > 0) chapters.Add(new(title, lines.ToArray()));
            lines.Clear();
        }
        using var input = new StringReader(text);
        while (input.ReadLine() is string raw) {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.Length <= 75 && Regex.IsMatch(line,
                @"^(?:[【\[（(「《]?\s*(?:第[零〇一二三四五六七八九十百千万两\d]+[卷章节回部篇]|Chapter\s+\d+\b|序章|尾声|楔子)|\d{3,5}(?:[、.．]\s*|\s+)\S.{0,32}$)", RegexOptions.IgnoreCase)) {
                Save();
                title = line;
            } else lines.AddRange(SplitLong(line));
        }
        Save();
        if (chapters.Count == 0) throw new InvalidDataException("没有找到可阅读的正文。");
        return new(id, name, "", chapters.ToArray());
    }

    // Keep extremely long lines navigable without splitting a UTF-16 surrogate pair.
    internal static IEnumerable<string> SplitLong(string line)
    {
        int start = 0;
        while (line.Length - start > 480) {
            int end = line.LastIndexOfAny(['。','！','？','；','，',' '], start + 479, 240);
            end = end < 0 ? start + 480 : end + 1;
            if (char.IsLowSurrogate(line[end])) end--;
            yield return line[start..end];
            start = end;
        }
        if (start < line.Length) yield return line[start..];
    }

    public static string[] Body(IElement root)
    {
        var output = new StringBuilder();
        void Walk(INode node, int depth)
        {
            if (depth > 128) throw new InvalidDataException("内容层级过深。");
            if (node is IText t) { output.Append(t.Data); return; }
            var tag = (node as IElement)?.LocalName;
            if (tag is "script" or "style" or "noscript" or "nav" or "template") return;
            if (tag == "img" && node is IElement img) output.Append(img.GetAttribute("alt"));
            bool block = tag is "br" or "p" or "div" or "section" or "li" or "blockquote" or "h1" or "h2" or "h3";
            if (block) output.Append('\n');
            foreach (var child in node.ChildNodes) Walk(child, depth + 1);
            if (block) output.Append('\n');
        }
        Walk(root, 0);
        return output.ToString().Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(SplitLong).ToArray();
    }

    static Book Epub(Stream stream, string id, string name)
    {
        using var zip = new ZipArchive(stream);
        if (zip.Entries.Count > 8000) throw new InvalidDataException("电子书文件过多。");
        long remaining = 40 * 1024 * 1024;
        byte[] ReadEntry(string key)
        {
            var entry = zip.GetEntry(key) ?? throw new InvalidDataException($"电子书缺少资源 {key}");
            if (entry.Length > 8 * 1024 * 1024 || (remaining -= entry.Length) < 0)
                throw new InvalidDataException("电子书解压后过大。");
            using var s = entry.Open();
            var data = new byte[entry.Length];
            s.ReadExactly(data);
            if (s.ReadByte() >= 0) throw new InvalidDataException("资源长度不符。");
            return data;
        }
        XDocument Xml(string file)
        {
            using var r = XmlReader.Create(new MemoryStream(ReadEntry(file)),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
            return XDocument.Load(r);
        }
        var opf = Xml("META-INF/container.xml").Descendants().FirstOrDefault(x => x.Name.LocalName == "rootfile")
            ?.Attribute("full-path")?.Value ?? throw new InvalidDataException("EPUB 缺少目录。");
        var doc = Xml(opf);
        var items=new Dictionary<string,XElement>(StringComparer.Ordinal);
        foreach(var item in doc.Descendants().Where(x=>x.Name.LocalName=="item")) {
            var key=(string?)item.Attribute("id");
            if(string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace((string?)item.Attribute("href"))) continue;
            // Some exporters duplicate manifest IDs. Prefer the first entry backed by a local file.
            if(!items.TryAdd(key,item) && !Exists(items[key]) && Exists(item)) items[key]=item;
        }
        bool Exists(XElement item) {
            try {return zip.GetEntry(Resolve(item))!=null;}
            catch(Exception ex) when(ex is UriFormatException or InvalidDataException) {return false;}
        }
        string Resolve(XElement item)=>Relative(opf,(string?)item.Attribute("href")??"");
        string Relative(string file,string href) {
            var uri = new Uri(new Uri("https://archive.invalid/" + file),href);
            if (uri.Host != "archive.invalid") throw new InvalidDataException("不能读取外部 EPUB 资源。");
            return Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'));
        }
        string Meta(string key) => doc.Descendants().FirstOrDefault(x => x.Name.LocalName == key)?.Value.Trim() ?? "";
        var titles=new Dictionary<string,string>();
        var navigation=items.Values.Where(x=>((string?)x.Attribute("properties"))?.Split(' ').Contains("nav")==true ||
            (string?)x.Attribute("media-type")=="application/x-dtbncx+xml")
            .OrderByDescending(x=>x.Attribute("properties")!=null).Take(2);
        foreach(var toc in navigation) {
            try {
                string file=Resolve(toc);
                var xml=Xml(file);
                void Add(string? href,string? label) {
                    if(!string.IsNullOrWhiteSpace(href) && !string.IsNullOrWhiteSpace(label) &&
                        Uri.TryCreate(href,UriKind.Relative,out _)) titles.TryAdd(Relative(file,href),label.Trim());
                }
                var menu=xml.Descendants().FirstOrDefault(x=>x.Name.LocalName=="nav" &&
                    x.Attributes().Any(a=>a.Name.LocalName=="type" && a.Value.Split(' ').Contains("toc")))
                    ?? xml.Descendants().FirstOrDefault(x=>x.Name.LocalName=="nav");
                if(menu!=null) foreach(var a in menu.Descendants().Where(e=>e.Name.LocalName=="a"))
                    Add((string?)a.Attribute("href"),a.Value);
                foreach(var point in xml.Descendants().Where(x=>x.Name.LocalName=="navPoint"))
                    Add((string?)point.Elements().FirstOrDefault(x=>x.Name.LocalName=="content")?.Attribute("src"),
                        point.Elements().FirstOrDefault(x=>x.Name.LocalName=="navLabel")?.Value);
            } catch(XmlException) { /* Optional, fall back to spine headings. */ }
            catch(UriFormatException) {}
            catch(InvalidDataException) when(remaining>=0) {}
        }
        var parser = new HtmlParser();
        var chapters = new List<Chapter>();
        foreach (var entry in doc.Descendants().Where(x => x.Name.LocalName == "itemref")) {
            if (!items.TryGetValue((string?)entry.Attribute("idref") ?? "", out var item)) continue;
            if ((string?)item.Attribute("media-type") is not ("application/xhtml+xml" or "text/html")) continue;
            var file=Resolve(item);
            using var page = parser.ParseDocument(Encoding.UTF8.GetString(ReadEntry(file)));
            if (page.Body == null) continue;
            string title=titles.GetValueOrDefault(file) ?? page.QuerySelector("h1,h2,h3")?.TextContent.Trim() ?? page.Title?.Trim() ?? "";
            var body = Body(page.Body);
            if (body.Length > 1 && body[0] == title) body = body[1..];
            if (body.Length > 0) chapters.Add(new(title.Length > 0 ? title : $"第 {chapters.Count + 1} 节", body));
        }
        if (chapters.Count == 0) throw new InvalidDataException("未找到可阅读的 EPUB 文字，请使用无加密的文字版。");
        byte[]? cover = null;
        var coverItem = items.Values.FirstOrDefault(x => ((string?)x.Attribute("properties"))?.Contains("cover-image") == true);
        var coverId=(string?)doc.Descendants().FirstOrDefault(x=>x.Name.LocalName=="meta" &&
            (string?)x.Attribute("name")=="cover")?.Attribute("content");
        if(coverItem==null && coverId!=null) items.TryGetValue(coverId,out coverItem);
        if (coverItem != null && zip.GetEntry(Resolve(coverItem))?.Length <= 1024 * 1024)
            cover = ReadEntry(Resolve(coverItem));
        return new(id, Meta("title") is { Length: > 0 } titleText ? titleText : name, Meta("creator"), chapters.ToArray(), Cover: cover);
    }
}