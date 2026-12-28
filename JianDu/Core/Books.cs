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

    static readonly Regex Heading=new(
        @"^(?:[━—*#=\s【\[（(「《『〔〖·]*)(?:(?:(?:正文|番外篇?|外传|序卷|终卷)\s*)?(?:第\s*|(?=\d)|(?=[零〇一二三四五六七八九十百千万两]+[卷章节節回部篇幕集话話场折](?:$|[\s：:、】）])))[零〇一二三四五六七八九十百千万两壹贰叁肆伍陆柒捌玖拾佰仟\d]+\s*[卷章节節回部篇幕集话話场折](?!(?:课|车|事|的|时|是|了|中|后|前|上|下)[，。！？])|(?:卷|章|回|篇|部|番外)\s*[零〇一二三四五六七八九十百千万两\d]+|(?:chapter|part|volume|book|vol\.?|ch\.?)\s*(?:\d+|[ivxlcdm]+)\b|(?:序章|序言|前言|前传|尾声|尾聲|楔子|引子|后记|後記|终章|終章|大结局|番外篇?|外传|完本感言|内容简介|作者序)(?:$|[\s：:、.（【】）》\d一二三四五六七八九十])|\d{1,5}(?:[、．)）】\]》]|[.](?!\d)|[:：](?!\d)|\s+)\s*[^\s，。！？；：]{1,30}$|[一二三四五六七八九十百千]{1,5}[、．)）】\]》]\s*(?![一二三四五六七八九十百千两]+[个天年次人句步米里点分秒])[^\s，。！？；：]{1,14}$|\d{1,5}[】）\]]?$)",
        RegexOptions.IgnoreCase|RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(100));
    public static bool IsHeading(string text)
    {
        if(text.Length is 0 or >95 || text.EndsWith('。') || text.EndsWith("。”")) return false;
        return Heading.IsMatch(text);
    }
    // Some exports mix a consecutive outer index with repeated, unrelated numbering in the text.
    static readonly Regex ExportHeading=new(@"^【(\d{1,6})\s+第\s*\1\s*章】$",
        RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(100));
    static bool HasExportIndex(string text)
    {
        if(!text.Contains('【')) return false;
        using var input=new StringReader(text);
        int expected=1;
        while(input.ReadLine() is string raw) {
            var line=raw.Trim();
            if(line.Length>30 || !line.StartsWith('【')) continue;
            var match=ExportHeading.Match(line);
            if(match.Success && (!int.TryParse(match.Groups[1].Value,out int n) || n!=expected++)) return false;
        }
        return expected>3;
    }
    public static Book Txt(string id, string name, string text)
    {
        bool outer=HasExportIndex(text);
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
            if (outer ? line.Length<=30 && ExportHeading.IsMatch(line) : IsHeading(line)) {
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

    public static string[] Body(IElement root)=>Extract(root,null);
    static string[] Extract(IElement root,Action<IElement,StringBuilder>? boundary)
    {
        var output = new StringBuilder();
        void Walk(INode node, int depth)
        {
            if (depth > 128) throw new InvalidDataException("内容层级过深。");
            if (node is IText t) { output.Append(t.Data); return; }
            var tag = (node as IElement)?.LocalName;
            if (tag is "script" or "style" or "noscript" or "nav" or "template") return;
            if(node is IElement element) boundary?.Invoke(element,output);
            if (tag == "img" && node is IElement img) output.Append(img.GetAttribute("alt"));
            bool block = tag is "h4" or "h5" or "h6" or "br" or "p" or "div" or "section" or "li" or "blockquote" or "h1" or "h2" or "h3";
            if (block) output.Append('\n');
            foreach (var child in node.ChildNodes) Walk(child, depth + 1);
            if (block) output.Append('\n');
        }
        Walk(root, 0);
        return Paragraphs(output);
    }
    static string[] Paragraphs(StringBuilder output)=>output.ToString()
        .Split('\n',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries).SelectMany(SplitLong).ToArray();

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
        var titles=new Dictionary<string,Dictionary<string,string>>(StringComparer.Ordinal);
        var navigation=items.Values.Where(x=>((string?)x.Attribute("properties"))?.Split(' ').Contains("nav")==true ||
            (string?)x.Attribute("media-type")=="application/x-dtbncx+xml")
            .OrderByDescending(x=>x.Attribute("properties")!=null).Take(2);
        foreach(var toc in navigation) {
            try {
                string file=Resolve(toc);
                var xml=Xml(file);
                void Add(string? href,string? label) {
                    if(string.IsNullOrWhiteSpace(href) || string.IsNullOrWhiteSpace(label) ||
                        !Uri.TryCreate(href,UriKind.Relative,out _)) return;
                    var target=Relative(file,href);
                    var parts=href.Split('#',2);
                    var anchor=parts.Length==2?Uri.UnescapeDataString(parts[1]):"";
                    if(!titles.TryGetValue(target,out var map)) titles[target]=map=new(StringComparer.Ordinal);
                    map.TryAdd(anchor,label.Trim());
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
            var labels=titles.GetValueOrDefault(file)??new();
            string fallback=labels.GetValueOrDefault("")??page.QuerySelector("h1,h2,h3")?.TextContent.Trim()??page.Title?.Trim()??"";
            var markers=new Dictionary<IElement,string>();
            foreach(var e in page.Body.QuerySelectorAll("[id],a[name]")) {
                string key=e.Id is {Length:>0} elementId?elementId:e.GetAttribute("name")??"";
                if(key!="" && labels.TryGetValue(key,out var nameAt)) markers.TryAdd(e,nameAt);
            }
            if(markers.Count<2) {
                foreach(var e in page.Body.QuerySelectorAll("h1,h2,h3,h4,.chapter-title,.chapterTitle")) {
                    string text=e.TextContent.Trim();
                    if(text.Length is >0 and <=120 && (IsHeading(text) || (markers.Count==0 && labels.Count==0 && e.LocalName=="h1")))
                        markers.TryAdd(e,text);
                }
            }
            if(markers.Count==0 && labels.Count==1) fallback=labels.Values.First();
            string title=fallback;
            void Finish(string[] lines) {
                if(lines.Length==0) return;
                if(lines.Length>1 && lines[0]==title) lines=lines[1..];
                chapters.Add(new(title.Length>0?title:$"第 {chapters.Count+1} 节",lines));
            }
            var tail=Extract(page.Body,(element,buffer)=>{
                if(!markers.TryGetValue(element,out var label)) return;
                if(buffer.Length>0) {Finish(Paragraphs(buffer));buffer.Clear();}
                title=label;
            });
            Finish(tail);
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