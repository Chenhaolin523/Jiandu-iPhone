using System.Buffers.Binary;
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
                   string Source = "", string Url = "", byte[]? Cover = null, string Intro = "")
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
    const int MaxDecompressed = 40 * 1024 * 1024;
    public static readonly string[] CoreExtensions = [
        ".txt", ".epub", ".mobi", ".azw", ".azw3", ".prc",
        ".fb2", ".docx", ".html", ".htm", ".xhtml", ".md", ".markdown", ".rtf"
    ];
    public static readonly string[] AllExtensions = [..CoreExtensions, ".pdf"];
    public static bool IsSupported(string path) =>
        AllExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    static string DecodeText(byte[] bytes, int? preferredCodePage = null)
    {
        if (bytes.Length >= 2 && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF))) {
            using var r = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, true);
            return r.ReadToEnd();
        }
        if (preferredCodePage is int cp and not 65001) {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(cp).GetString(bytes);
        }
        try {
            using var reader = new StreamReader(new MemoryStream(bytes), new UTF8Encoding(false, true), true);
            return reader.ReadToEnd();
        } catch (DecoderFallbackException) {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(54936).GetString(bytes);
        }
    }

    public static Book Read(string path)
    {
        if (new FileInfo(path).Length > MaxFile) throw new InvalidDataException("目前支持 24 MB 以内的书籍。");
        using var file = File.OpenRead(path);
        var id = Convert.ToHexString(SHA256.HashData(file));
        file.Position = 0;
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch {
            ".epub" => Epub(file, id, name),
            ".mobi" or ".azw" or ".azw3" or ".prc" => Mobi(File.ReadAllBytes(path), id, name),
            ".fb2" => Fb2(file, id, name),
            ".docx" => Docx(file, id, name),
            ".html" or ".htm" or ".xhtml" => Html(DecodeText(File.ReadAllBytes(path)), id, name),
            ".md" or ".markdown" => Markdown(DecodeText(File.ReadAllBytes(path)), id, name),
            ".rtf" => Rtf(File.ReadAllBytes(path), id, name),
            ".txt" => Txt(id, name, DecodeText(File.ReadAllBytes(path))),
            _ => throw new InvalidDataException($"暂不支持 {ext} 格式，支持 TXT、EPUB、MOBI、AZW3、FB2、DOCX、HTML、MD、RTF 和 PDF。")
        };
    }

    static readonly Regex Heading=new(
        @"^(?:[━—*#=\s【\[（(「《『〔〖·★☆◆◇■□●○►▸]*)(?:(?:(?:正文|番外篇?|外传|序卷|终卷)\s*)?(?:第\s*|(?=\d)|(?=[零〇一二三四五六七八九十百千万两]+[卷章节節回部篇幕集话話场折](?:$|[\s：:、】）])))[零〇一二三四五六七八九十百千万两壹贰叁肆伍陆柒捌玖拾佰仟\d]+\s*[卷章节節回部篇幕集话話场折](?!(?:课|车|事|的|时|是|了|中|后|前|上|下)[，。！？])|(?:卷|章|回|篇|部|番外)\s*[零〇一二三四五六七八九十百千万两\d]+|(?:chapter|part|volume|book|vol\.?|ch\.?)\s*(?:\d+|[ivxlcdm]+)\b|(?:序章|序言|前言|前传|尾声|尾聲|楔子|引子|后记|後記|终章|終章|大结局|番外篇?|外传|完本感言|内容简介|作者序)(?:$|[\s：:、.（【】）》\d一二三四五六七八九十])|\d{1,5}(?:[、．)）】\]》]|[.](?!\d)|[:：](?!\d)|\s+)\s*[^\s。；：][^。；]{0,34}$|[一二三四五六七八九十百千]{1,5}[、．)）】\]》]\s*(?![一二三四五六七八九十百千两]+[个天年次人句步米里点分秒])[^\s。；：][^。；]{0,16}$|\d{1,5}[】）\]]?$)",
        RegexOptions.IgnoreCase|RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(100));
    public static bool IsHeading(string text)
    {
        if(text.Length is 0 or >95 || text.EndsWith('。') || text.EndsWith("。”")) return false;
        return Heading.IsMatch(text);
    }
    // Some exports mix a monotonically increasing outer index with repeated, unrelated numbering in the text.
    static readonly Regex ExportHeading=new(@"^【(\d{1,6})\s+第\s*\1\s*章】$",
        RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(100));
    static bool HasExportIndex(string text)
    {
        if(!text.Contains('【')) return false;
        using var input=new StringReader(text);
        int last=0,count=0;
        while(input.ReadLine() is string raw) {
            var line=raw.Trim();
            if(line.Length>30 || !line.StartsWith('【')) continue;
            var match=ExportHeading.Match(line);
            if(!match.Success) continue;
            if(!int.TryParse(match.Groups[1].Value,out int n) || n<=last) return false;
            if(count==0 && n>5) return false;
            last=n;count++;
        }
        return count>=3;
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
        var entryMap=new Dictionary<string,ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach(var z in zip.Entries) entryMap.TryAdd(z.FullName.Replace('\\','/'),z);
        ZipArchiveEntry? FindEntry(string key)=>zip.GetEntry(key) ?? entryMap.GetValueOrDefault(key.Replace('\\','/'));
        long remaining = 40 * 1024 * 1024;
        byte[] ReadEntry(string key)
        {
            var entry = FindEntry(key) ?? throw new InvalidDataException($"电子书缺少资源 {key}");
            if (entry.Length > 8 * 1024 * 1024 || (remaining -= entry.Length) < 0)
                throw new InvalidDataException("电子书解压后过大。");
            using var s = entry.Open();
            var data = new byte[entry.Length];
            s.ReadExactly(data);
            if (s.ReadByte() >= 0) throw new InvalidDataException("资源长度不符。");
            return data;
        }
        static string DecodeText(byte[] bytes) {
            try {
                using var r=new StreamReader(new MemoryStream(bytes),new UTF8Encoding(false,true),true);
                return r.ReadToEnd();
            } catch(DecoderFallbackException) {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                return Encoding.GetEncoding(54936).GetString(bytes);
            }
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
            try {return FindEntry(Resolve(item))!=null;}
            catch(Exception ex) when(ex is UriFormatException or InvalidDataException) {return false;}
        }
        string Resolve(XElement item)=>Relative(opf,(string?)item.Attribute("href")??"");
        string Relative(string file,string href) {
            var uri = new Uri(new Uri("https://archive.invalid/" + file.Replace('\\','/')),href.Replace('\\','/'));
            if (uri.Host != "archive.invalid") throw new InvalidDataException("不能读取外部 EPUB 资源。");
            return Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'));
        }
        string Meta(string key) => doc.Descendants().FirstOrDefault(x => x.Name.LocalName == key)?.Value.Trim() ?? "";
        var parser = new HtmlParser();
        var titles=new Dictionary<string,Dictionary<string,string>>(StringComparer.OrdinalIgnoreCase);
        var spineTocId=(string?)doc.Descendants().FirstOrDefault(x=>x.Name.LocalName=="spine")?.Attribute("toc");
        var navigation=items.Values.Where(x=>((string?)x.Attribute("properties"))?.Split(' ').Contains("nav")==true ||
            (string?)x.Attribute("media-type")=="application/x-dtbncx+xml" ||
            (!string.IsNullOrEmpty(spineTocId) && (string?)x.Attribute("id")==spineTocId))
            .OrderByDescending(x=>((string?)x.Attribute("properties"))?.Split(' ').Contains("nav")==true).Take(3);
        foreach(var toc in navigation) {
            try {
                string file=Resolve(toc);
                void Add(string? href,string? label) {
                    if(string.IsNullOrWhiteSpace(href) || string.IsNullOrWhiteSpace(label) ||
                        !Uri.TryCreate(href.Trim(),UriKind.Relative,out _)) return;
                    var cleanHref=href.Trim();
                    var target=Relative(file,cleanHref);
                    var parts=cleanHref.Split('#',2);
                    var anchor=parts.Length==2?Uri.UnescapeDataString(parts[1]):"";
                    if(!titles.TryGetValue(target,out var map)) titles[target]=map=new(StringComparer.Ordinal);
                    map.TryAdd(anchor,label.Trim());
                }
                bool isNav=((string?)toc.Attribute("properties"))?.Split(' ').Contains("nav")==true ||
                    file.EndsWith(".xhtml",StringComparison.OrdinalIgnoreCase) || file.EndsWith(".html",StringComparison.OrdinalIgnoreCase);
                if(isNav) {
                    using var navDoc=parser.ParseDocument(DecodeText(ReadEntry(file)));
                    var menu=navDoc.QuerySelectorAll("nav").FirstOrDefault(e=>
                        e.Attributes.Any(a=>a.LocalName=="type" && a.Value.Split(' ').Contains("toc")))
                        ?? navDoc.QuerySelector("nav") ?? navDoc.Body;
                    if(menu!=null) foreach(var a in menu.QuerySelectorAll("a[href]"))
                        Add(a.GetAttribute("href"),a.TextContent);
                } else {
                    var xml=Xml(file);
                    foreach(var point in xml.Descendants().Where(x=>x.Name.LocalName=="navPoint"))
                        Add((string?)point.Elements().FirstOrDefault(x=>x.Name.LocalName=="content")?.Attribute("src"),
                            point.Elements().FirstOrDefault(x=>x.Name.LocalName=="navLabel")?.Value);
                }
            } catch(XmlException) { /* Optional, fall back to spine headings. */ }
            catch(UriFormatException) {}
            catch(InvalidDataException) when(remaining>=0) {}
        }
        var chapters = new List<Chapter>();
        foreach (var entry in doc.Descendants().Where(x => x.Name.LocalName == "itemref")) {
            if (!items.TryGetValue((string?)entry.Attribute("idref") ?? "", out var item)) continue;
            if ((string?)item.Attribute("media-type") is not ("application/xhtml+xml" or "text/html")) continue;
            var file=Resolve(item);
            using var page = parser.ParseDocument(DecodeText(ReadEntry(file)));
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
            // Fallback for multi-chapter XHTML files that wrap chapter titles in <p> or leaf <div> elements without anchors.
            if(markers.Count<2) {
                var blockHeadings=page.Body.QuerySelectorAll("p,div").Where(e=>
                    !e.Children.Any(c=>c.LocalName is "p" or "div" or "section" or "article"))
                    .Select(e=>(El:e,Text:e.TextContent.Trim()))
                    .Where(x=>x.Text.Length is >0 and <=95 && IsHeading(x.Text)).ToList();
                if(blockHeadings.Count>=2) {
                    foreach(var (el,text) in blockHeadings) markers.TryAdd(el,text);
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
        if (coverItem != null && FindEntry(Resolve(coverItem))?.Length <= 1024 * 1024)
            cover = ReadEntry(Resolve(coverItem));
        return new(id, Meta("title") is { Length: > 0 } titleText ? titleText : name, Meta("creator"), chapters.ToArray(), Cover: cover, Intro: Meta("description"));
    }

    static Book Html(string markup, string id, string name, string author = "", string intro = "")
    {
        var parser = new HtmlParser();
        using var doc = parser.ParseDocument(markup);
        var root = doc.Body ?? doc.DocumentElement ?? throw new InvalidDataException("没有找到可阅读的正文。");
        string title = doc.Title?.Trim() is { Length: > 0 } t ? t : name;
        var markers = new Dictionary<IElement, string>();
        foreach (var e in root.QuerySelectorAll("h1,h2,h3,h4,.chapter-title,.chapterTitle")) {
            string text = e.TextContent.Trim();
            if (text.Length is > 0 and <= 120) markers.TryAdd(e, text);
        }
        if (markers.Count < 2) {
            var blockHeadings = root.QuerySelectorAll("p,div").Where(e =>
                !e.Children.Any(c => c.LocalName is "p" or "div" or "section" or "article"))
                .Select(e => (El: e, Text: e.TextContent.Trim()))
                .Where(x => x.Text.Length is > 0 and <= 95 && IsHeading(x.Text)).ToList();
            if (blockHeadings.Count >= 2)
                foreach (var (el, text) in blockHeadings) markers.TryAdd(el, text);
        }
        if (markers.Count == 0) {
            var lines = Body(root);
            if (lines.Length == 0) throw new InvalidDataException("没有找到可阅读的正文。");
            var parsed = Txt(id, title, string.Join('\n', lines));
            return parsed with { Author = author, Intro = intro };
        }
        var chapters = new List<Chapter>();
        string current = "正文";
        void Finish(string[] lines)
        {
            if (lines.Length == 0) return;
            if (lines.Length > 1 && lines[0] == current) lines = lines[1..];
            chapters.Add(new(current.Length > 0 ? current : $"第 {chapters.Count + 1} 节", lines));
        }
        var tail = Extract(root, (element, buffer) => {
            if (markers.TryGetValue(element, out var label)) {
                if (buffer.Length > 0) { Finish(Paragraphs(buffer)); buffer.Clear(); }
                current = label;
            } else if (element.LocalName.EndsWith("pagebreak", StringComparison.OrdinalIgnoreCase) && buffer.Length > 0) {
                Finish(Paragraphs(buffer)); buffer.Clear();
                current = $"第 {chapters.Count + 1} 节";
            }
        });
        Finish(tail);
        if (chapters.Count == 0) throw new InvalidDataException("没有找到可阅读的正文。");
        return new(id, title, author, chapters.ToArray(), Intro: intro);
    }

    static Book Mobi(byte[] data, string id, string name)
    {
        if (data.Length < 86) throw new InvalidDataException("MOBI/AZW 文件头不完整。");
        int numRecords = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(76, 2));
        if (numRecords < 2 || 78 + numRecords * 8 > data.Length)
            throw new InvalidDataException("MOBI/AZW 记录表无效。");
        var offsets = new int[numRecords + 1];
        for (int i = 0; i < numRecords; i++) {
            uint off = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(78 + i * 8, 4));
            if (off > (uint)data.Length || (i > 0 && off < (uint)offsets[i - 1]))
                throw new InvalidDataException("MOBI/AZW 记录偏移无效。");
            offsets[i] = (int)off;
        }
        offsets[numRecords] = data.Length;
        var rec0 = data.AsSpan(offsets[0], offsets[1] - offsets[0]);
        if (rec0.Length < 16) throw new InvalidDataException("MOBI/AZW 头部损坏。");
        ushort compression = BinaryPrimitives.ReadUInt16BigEndian(rec0[..2]);
        ushort textRecords = BinaryPrimitives.ReadUInt16BigEndian(rec0.Slice(8, 2));
        ushort encryption = BinaryPrimitives.ReadUInt16BigEndian(rec0.Slice(12, 2));
        if (encryption != 0) throw new InvalidDataException("不支持带 DRM 加密的电子书，请使用无加密版本。");
        if (compression == 17480) throw new InvalidDataException("暂不支持 HuffCDIC 压缩的 MOBI/AZW 文件，请转换为 EPUB 或 TXT 后导入。");
        if (compression is not (1 or 2)) throw new InvalidDataException("不支持的 MOBI 压缩格式。");

        string title = name, author = "", intro = "";
        int encodingCp = 65001;
        uint extraFlags = 0;
        if (rec0.Length >= 132 && Encoding.ASCII.GetString(rec0.Slice(16, 4)) == "MOBI") {
            uint headerLen = BinaryPrimitives.ReadUInt32BigEndian(rec0.Slice(20, 4));
            uint enc = BinaryPrimitives.ReadUInt32BigEndian(rec0.Slice(28, 4));
            if (enc == 1252) encodingCp = 1252;
            else if (enc == 65001) encodingCp = 65001;
            int fullOffset = (int)BinaryPrimitives.ReadUInt32BigEndian(rec0.Slice(84, 4));
            int fullLen = (int)BinaryPrimitives.ReadUInt32BigEndian(rec0.Slice(88, 4));
            if (fullOffset > 0 && fullLen > 0 && fullOffset + fullLen <= rec0.Length) {
                var t = DecodeText(rec0.Slice(fullOffset, fullLen).ToArray(), encodingCp).Trim('\0', ' ', '\r', '\n');
                if (t.Length > 0) title = t;
            }
            if (headerLen >= 228 && rec0.Length >= 244)
                extraFlags = BinaryPrimitives.ReadUInt16BigEndian(rec0.Slice(242, 2));
            uint exthFlags = BinaryPrimitives.ReadUInt32BigEndian(rec0.Slice(128, 4));
            int exthStart = 16 + (int)headerLen;
            if ((exthFlags & 0x40) != 0 && exthStart + 12 <= rec0.Length &&
                Encoding.ASCII.GetString(rec0.Slice(exthStart, 4)) == "EXTH") {
                int exthCount = (int)BinaryPrimitives.ReadUInt32BigEndian(rec0.Slice(exthStart + 8, 4));
                int pos = exthStart + 12;
                for (int i = 0; i < exthCount && pos + 8 <= rec0.Length; i++) {
                    uint recType = BinaryPrimitives.ReadUInt32BigEndian(rec0.Slice(pos, 4));
                    int recLen = (int)BinaryPrimitives.ReadUInt32BigEndian(rec0.Slice(pos + 4, 4));
                    if (recLen < 8 || pos + recLen > rec0.Length) break;
                    var valBytes = rec0.Slice(pos + 8, recLen - 8).ToArray();
                    if (recType == 100 && author == "") author = DecodeText(valBytes, encodingCp).Trim('\0', ' ', '\r', '\n');
                    else if (recType == 103 && intro == "") intro = DecodeText(valBytes, encodingCp).Trim('\0', ' ', '\r', '\n');
                    else if (recType == 503) {
                        var updated = DecodeText(valBytes, encodingCp).Trim('\0', ' ', '\r', '\n');
                        if (updated.Length > 0) title = updated;
                    }
                    pos += recLen;
                }
            }
        }
        int lastTextRecord = Math.Min(numRecords - 1, (int)textRecords);
        using var output = new MemoryStream();
        for (int r = 1; r <= lastTextRecord; r++) {
            var span = data.AsSpan(offsets[r], offsets[r + 1] - offsets[r]);
            int len = StripMobiTrailing(span, extraFlags);
            if (len <= 0) continue;
            var payload = span[..len];
            if (compression == 1) {
                if (output.Length + payload.Length > MaxDecompressed) throw new InvalidDataException("电子书解压后过大。");
                output.Write(payload);
            } else {
                DecompressPalmDoc(payload, output);
            }
        }
        string decoded = DecodeText(output.ToArray(), encodingCp);
        bool looksHtml = decoded.Contains("<p", StringComparison.OrdinalIgnoreCase) ||
            decoded.Contains("<div", StringComparison.OrdinalIgnoreCase) ||
            decoded.Contains("<br", StringComparison.OrdinalIgnoreCase) ||
            decoded.Contains("<html", StringComparison.OrdinalIgnoreCase) ||
            decoded.Contains("<body", StringComparison.OrdinalIgnoreCase);
        if (looksHtml) return Html(decoded, id, title, author, intro);
        return Txt(id, title, decoded) with { Author = author, Intro = intro };
    }

    static int StripMobiTrailing(ReadOnlySpan<byte> rec, uint flags)
    {
        int len = rec.Length;
        uint f = flags >> 1;
        while (f != 0 && len > 0) {
            if ((f & 1) != 0) {
                int size = 0, shift = 0, pos = len - 1;
                while (pos >= 0 && shift < 28) {
                    byte b = rec[pos--];
                    size |= (b & 0x7F) << shift;
                    shift += 7;
                    if ((b & 0x80) != 0) break;
                }
                if (size > 0 && size <= len) len -= size;
            }
            f >>= 1;
        }
        if ((flags & 1) != 0 && len > 0) {
            int overlap = (rec[len - 1] & 0x03) + 1;
            if (overlap <= len) len -= overlap;
        }
        return len;
    }

    static void DecompressPalmDoc(ReadOnlySpan<byte> src, MemoryStream dst)
    {
        int i = 0;
        while (i < src.Length) {
            if (dst.Length > MaxDecompressed) throw new InvalidDataException("电子书解压后过大。");
            byte b = src[i++];
            if (b == 0 || (b >= 0x09 && b <= 0x7F)) {
                dst.WriteByte(b);
            } else if (b <= 0x08) {
                int count = Math.Min(b, src.Length - i);
                if (count > 0) { dst.Write(src.Slice(i, count)); i += count; }
            } else if (b >= 0xC0) {
                dst.WriteByte((byte)' ');
                dst.WriteByte((byte)(b ^ 0x80));
            } else {
                if (i >= src.Length) break;
                int pair = (b << 8) | src[i++];
                int dist = (pair >> 3) & 0x7FF;
                int length = (pair & 0x07) + 3;
                if (dist == 0 || dist > dst.Length) continue;
                var buf = dst.GetBuffer();
                for (int k = 0; k < length; k++) {
                    long pos = dst.Length - dist;
                    byte copied = pos >= 0 && pos < buf.Length ? buf[pos] : (byte)0;
                    dst.WriteByte(copied);
                    buf = dst.GetBuffer();
                }
            }
        }
    }

    static Book Fb2(Stream stream, string id, string name)
    {
        using var r = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
        var doc = XDocument.Load(r);
        var titleInfo = doc.Descendants().FirstOrDefault(x => x.Name.LocalName == "title-info");
        string title = titleInfo?.Elements().FirstOrDefault(x => x.Name.LocalName == "book-title")?.Value.Trim() is { Length: > 0 } bt ? bt : name;
        var authorEl = titleInfo?.Elements().FirstOrDefault(x => x.Name.LocalName == "author");
        string author = authorEl == null ? "" : string.Join(" ", new[] {
            authorEl.Elements().FirstOrDefault(x => x.Name.LocalName == "first-name")?.Value.Trim(),
            authorEl.Elements().FirstOrDefault(x => x.Name.LocalName == "middle-name")?.Value.Trim(),
            authorEl.Elements().FirstOrDefault(x => x.Name.LocalName == "last-name")?.Value.Trim(),
            authorEl.Elements().FirstOrDefault(x => x.Name.LocalName == "nickname")?.Value.Trim()
        }.Where(s => !string.IsNullOrWhiteSpace(s)));
        string intro = titleInfo?.Elements().FirstOrDefault(x => x.Name.LocalName == "annotation") is { } ann
            ? string.Join("\n", ann.Descendants().Where(x => x.Name.LocalName == "p").Select(x => x.Value.Trim()).Where(s => s.Length > 0))
            : "";
        var chapters = new List<Chapter>();
        void CollectSection(XElement section,int depth=0)
        {
            if(depth>128) throw new InvalidDataException("FB2 章节嵌套过深。");
            var titleEl = section.Elements().FirstOrDefault(x => x.Name.LocalName == "title");
            string secTitle = titleEl == null ? "" : string.Join(" ", titleEl.Descendants()
                .Where(x => x.Name.LocalName == "p").Select(x => x.Value.Trim()).Where(s => s.Length > 0));
            var lines = new List<string>();
            foreach (var child in section.Elements()) {
                string tag = child.Name.LocalName;
                if (tag == "title") continue;
                if (tag == "section") {
                    if (lines.Count > 0) {
                        chapters.Add(new(secTitle.Length > 0 ? secTitle : $"第 {chapters.Count + 1} 节", lines.ToArray()));
                        lines.Clear();
                    }
                    CollectSection(child,depth+1);
                } else if (tag is "p" or "subtitle" or "v" or "text-author") {
                    string t = child.Value.Trim();
                    if (t.Length > 0) lines.AddRange(SplitLong(t));
                } else if (tag is "epigraph" or "cite" or "poem" or "stanza") {
                    foreach (var p in child.Descendants().Where(x => x.Name.LocalName is "p" or "v" or "text-author")) {
                        string t = p.Value.Trim();
                        if (t.Length > 0) lines.AddRange(SplitLong(t));
                    }
                }
            }
            if (lines.Count > 0)
                chapters.Add(new(secTitle.Length > 0 ? secTitle : $"第 {chapters.Count + 1} 节", lines.ToArray()));
        }
        var bodies = doc.Descendants().Where(x => x.Name.LocalName == "body").ToList();
        foreach (var body in bodies) CollectSection(body);
        if (chapters.Count == 0) throw new InvalidDataException("没有找到可阅读的 FB2 正文。");
        return new(id, title, author, chapters.ToArray(), Intro: intro);
    }

    static Book Docx(Stream stream, string id, string name)
    {
        using var zip = new ZipArchive(stream);
        if (zip.Entries.Count > 4000) throw new InvalidDataException("DOCX 文件条目过多。");
        long remaining=MaxDecompressed;
        XDocument? ReadXml(string entryName)
        {
            var entry = zip.GetEntry(entryName) ?? zip.Entries.FirstOrDefault(e => e.FullName.Equals(entryName, StringComparison.OrdinalIgnoreCase));
            if (entry == null) return null;
            if ((remaining-=entry.Length)<0) throw new InvalidDataException("DOCX 解压后过大。");
            using var s = entry.Open();
            using var r = XmlReader.Create(s, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, MaxCharactersInDocument = MaxDecompressed });
            return XDocument.Load(r);
        }
        var doc = ReadXml("word/document.xml") ?? throw new InvalidDataException("DOCX 缺少正文内容。");
        var core = ReadXml("docProps/core.xml");
        string title = core?.Descendants().FirstOrDefault(x => x.Name.LocalName == "title")?.Value.Trim() is { Length: > 0 } t ? t : name;
        string author = core?.Descendants().FirstOrDefault(x => x.Name.LocalName == "creator")?.Value.Trim() ?? "";
        string intro = core?.Descendants().FirstOrDefault(x => x.Name.LocalName == "description")?.Value.Trim() ?? "";
        var chapters = new List<Chapter>();
        var lines = new List<string>();
        string currentTitle = "正文";
        void Save()
        {
            if (lines.Count > 0) chapters.Add(new(currentTitle, lines.ToArray()));
            lines.Clear();
        }
        foreach (var p in doc.Descendants().Where(x => x.Name.LocalName == "p")) {
            var style = p.Elements().FirstOrDefault(x => x.Name.LocalName == "pPr")
                ?.Elements().FirstOrDefault(x => x.Name.LocalName == "pStyle")
                ?.Attributes().FirstOrDefault(a => a.Name.LocalName == "val")?.Value ?? "";
            var sb = new StringBuilder();
            foreach (var node in p.Descendants()) {
                if (node.Name.LocalName == "t") sb.Append(node.Value);
                else if (node.Name.LocalName == "tab") sb.Append(' ');
                else if (node.Name.LocalName == "br") sb.Append('\n');
            }
            foreach (var raw in sb.ToString().Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)) {
                bool isStyleHeading = style.StartsWith("Heading", StringComparison.OrdinalIgnoreCase) ||
                    style.StartsWith("Title", StringComparison.OrdinalIgnoreCase) ||
                    style.Contains("标题") || style.Equals("1") || style.Equals("2");
                if ((isStyleHeading && raw.Length <= 95) || IsHeading(raw)) {
                    Save();
                    currentTitle = raw;
                } else {
                    lines.AddRange(SplitLong(raw));
                }
            }
        }
        Save();
        if (chapters.Count == 0) throw new InvalidDataException("没有找到可阅读的 DOCX 正文。");
        return new(id, title, author, chapters.ToArray(), Intro: intro);
    }

    static readonly Regex MdImage = new(@"!\[([^\]]*)\]\([^)]*\)", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    static readonly Regex MdLink = new(@"\[([^\]]+)\]\([^)]*\)", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    static readonly Regex MdInline = new(@"(\*\*|__|\*|_|~~|`)", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    static Book Markdown(string text, string id, string name)
    {
        var chapters = new List<Chapter>();
        var lines = new List<string>();
        string title = "正文";
        string bookTitle = name;
        bool inCodeFence = false;
        void Save()
        {
            if (lines.Count > 0) chapters.Add(new(title, lines.ToArray()));
            lines.Clear();
        }
        using var reader = new StringReader(text);
        while (reader.ReadLine() is string raw) {
            var line = raw.Trim();
            if (line.StartsWith("```") || line.StartsWith("~~~")) { inCodeFence = !inCodeFence; continue; }
            if (line.Length == 0) continue;
            if (!inCodeFence && line.StartsWith('#')) {
                int hashes = 0;
                while (hashes < line.Length && line[hashes] == '#') hashes++;
                if (hashes is >= 1 and <= 6 && (hashes == line.Length || line[hashes] == ' ')) {
                    string heading = line[hashes..].Trim().TrimEnd('#').Trim();
                    if (heading.Length > 0) {
                        if (hashes == 1 && chapters.Count == 0 && lines.Count == 0 && bookTitle == name) bookTitle = heading;
                        Save();
                        title = heading;
                        continue;
                    }
                }
            }
            if (!inCodeFence) {
                if (line is "---" or "***" or "___") continue;
                if (line.StartsWith("> ")) line = line[2..].TrimStart();
                else if (line.StartsWith("- ") || line.StartsWith("* ")) line = line[2..].TrimStart();
                line = MdImage.Replace(line, "$1");
                line = MdLink.Replace(line, "$1");
                line = MdInline.Replace(line, "");
            }
            if (line.Length == 0) continue;
            if (!inCodeFence && IsHeading(line)) { Save(); title = line; }
            else lines.AddRange(SplitLong(line));
        }
        Save();
        if (chapters.Count == 0) throw new InvalidDataException("没有找到可阅读的正文。");
        return new(id, bookTitle, "", chapters.ToArray());
    }

    static readonly HashSet<string> RtfSkipDestinations = new(StringComparer.OrdinalIgnoreCase) {
        "fonttbl", "colortbl", "stylesheet", "info", "pict", "object", "header", "headerl",
        "headerr", "headerf", "footer", "footerl", "footerr", "footerf", "listtable",
        "listoverridetable", "revtbl", "rsidtbl", "generator", "fldinst", "datastore",
        "themedata", "colorschememapping", "latentstyles"
    };
    static Book Rtf(byte[] bytes, string id, string name)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        string raw = Encoding.Latin1.GetString(bytes);
        var output = new StringBuilder();
        var hexBuf = new List<byte>();
        int codePage = 54936;
        var ucStack = new Stack<int>();
        var skipStack = new Stack<bool>();
        int uc = 1;
        bool skipping = false;
        int skipChars = 0;

        void FlushHex()
        {
            if (hexBuf.Count == 0) return;
            var arr = hexBuf.ToArray();
            hexBuf.Clear();
            if (!skipping) output.Append(Encoding.GetEncoding(codePage).GetString(arr));
        }

        for (int i = 0; i < raw.Length; i++) {
            char ch = raw[i];
            if (ch == '{') {
                FlushHex();
                if(ucStack.Count>=512) throw new InvalidDataException("RTF 内容嵌套过深。");
                ucStack.Push(uc);
                skipStack.Push(skipping);
                continue;
            }
            if (ch == '}') {
                FlushHex();
                uc = ucStack.Count > 0 ? ucStack.Pop() : 1;
                skipping = skipStack.Count > 0 && skipStack.Pop();
                continue;
            }
            if (ch is '\r' or '\n') continue;
            if (ch == '\\') {
                if (i + 1 >= raw.Length) break;
                char next = raw[i + 1];
                if (next == '\'') {
                    i += 2;
                    if (i + 1 < raw.Length && int.TryParse(raw.AsSpan(i, 2), System.Globalization.NumberStyles.HexNumber, null, out int hex)) {
                        i++;
                        if (skipChars > 0) skipChars--;
                        else if (!skipping) hexBuf.Add((byte)hex);
                    }
                    continue;
                }
                FlushHex();
                if (next == '*') { skipping = true; i++; continue; }
                if (next is '\\' or '{' or '}') {
                    i++;
                    if (skipChars > 0) skipChars--;
                    else if (!skipping) output.Append(next);
                    continue;
                }
                if (next == '~') { i++; if (!skipping) output.Append(' '); continue; }
                if (next == '\r' || next == '\n') { i++; if (!skipping) output.Append('\n'); continue; }
                if (!char.IsAsciiLetter(next)) { i++; continue; }
                int wordStart = i + 1;
                int j = wordStart;
                while (j < raw.Length && char.IsAsciiLetter(raw[j])) j++;
                string word = raw[wordStart..j];
                int numStart = j;
                if (j < raw.Length && (raw[j] == '-' || char.IsAsciiDigit(raw[j]))) {
                    j++;
                    while (j < raw.Length && char.IsAsciiDigit(raw[j])) j++;
                }
                int? param = j > numStart && int.TryParse(raw[numStart..j], out int parsed) ? parsed : null;
                if (j < raw.Length && raw[j] == ' ') j++;
                i = j - 1;
                if (RtfSkipDestinations.Contains(word)) { skipping = true; continue; }
                if (word == "ansicpg" && param is int cp) codePage = cp == 936 ? 54936 : cp;
                else if (word == "uc" && param is int ucv and >= 0 and <= 8) uc = ucv;
                else if (word == "u" && param is int code) {
                    if (!skipping) output.Append((char)(code < 0 ? code + 65536 : code));
                    skipChars = uc;
                } else if (!skipping) {
                    if (word is "par" or "line" or "page" or "sect") output.Append('\n');
                    else if (word == "tab") output.Append(' ');
                }
                continue;
            }
            FlushHex();
            if (skipChars > 0) { skipChars--; continue; }
            if (!skipping) output.Append(ch);
        }
        FlushHex();
        return Txt(id, name, output.ToString());
    }
}