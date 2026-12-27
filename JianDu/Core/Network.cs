using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace ReadBox;

public static class Transport
{
    public static HttpClient Client() => new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(20) };
    public static Uri Https(string url)
    {
        if (!Uri.TryCreate(url,UriKind.Absolute,out var uri) || uri.Scheme != "https" || uri.UserInfo.Length != 0)
            throw new InvalidDataException("仅接受不含账号密码的 HTTPS 地址。");
        return uri;
    }
    public static async Task<string> Text(HttpResponseMessage response, CancellationToken token)
    {
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(4 * 1024 * 1024);
        return await response.Content.ReadAsStringAsync(token);
    }
}

public sealed class Dav(HttpClient client)
{
    public static Snapshot Merge(Snapshot a, Snapshot b)
    {
        if (a.Version != 1 || b.Version != 1) throw new InvalidDataException("不支持此进度文件版本。");
        var all = a.Books.Concat(b.Books).ToList();
        long max = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeMilliseconds();
        foreach (var x in all) {
            if (string.IsNullOrEmpty(x.Id) || x.At.Chapter < 0 || x.At.Row < 0 || x.At.Modified > max ||
                x.Marks.Any(m=>m.Chapter < 0 || m.Row < 0 || m.Label is null))
                throw new InvalidDataException("远端进度无效。");
        }
        return new(1,all.GroupBy(x=>x.Id).Select(g=>new Progress(g.Key,g.MaxBy(x=>x.At.Modified)!.At,
            g.SelectMany(x=>x.Marks).DistinctBy(m=>(m.Chapter,m.Row)).ToArray())).ToArray());
    }
    public async Task<Snapshot> Sync(Snapshot local,string folder,string user,string password,CancellationToken token)
    {
        var dir = Transport.Https(folder.TrimEnd('/') + "/");
        if (dir.Query != "" || dir.Fragment != "") throw new InvalidDataException("请填写 WebDAV 文件夹地址。");
        var file = new Uri(dir,"jiandu-codex-progress-v1.json");
        HttpRequestMessage Request(HttpMethod method) {
            var request = new HttpRequestMessage(method,file);
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + password)));
            return request;
        }
        using var get = Request(HttpMethod.Get);
        using var response = await client.SendAsync(get,HttpCompletionOption.ResponseHeadersRead,token);
        using var put = Request(HttpMethod.Put);
        var merged = local;
        if (response.StatusCode == HttpStatusCode.NotFound) put.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        else {
            var remote = JsonSerializer.Deserialize(await Transport.Text(response,token),ModelJson.Default.Snapshot)
                ?? throw new InvalidDataException("远端进度为空。");
            merged = Merge(local,remote);
            if (response.Headers.ETag is not { IsWeak:false } tag)
                throw new InvalidDataException("服务器缺少强 ETag，已取消同步以免覆盖其他设备的修改。");
            put.Headers.IfMatch.Add(tag);
        }
        var data = JsonSerializer.Serialize(merged,ModelJson.Default.Snapshot);
        if (Encoding.UTF8.GetByteCount(data) > 4 * 1024 * 1024) throw new InvalidDataException("进度文件超过 4 MB。");
        put.Content = new StringContent(data,Encoding.UTF8,"application/json");
        using var result = await client.SendAsync(put,HttpCompletionOption.ResponseHeadersRead,token);
        if (result.StatusCode == HttpStatusCode.PreconditionFailed) throw new InvalidDataException("另一设备刚更新了进度，请重试。");
        result.EnsureSuccessStatusCode();
        return merged;
    }
}

public record Source(string Url,string Name,string Group,string Json,JsonElement Root)
{
    public static IEnumerable<Source> Parse(string text)
    {
        using var doc = JsonDocument.Parse(text.TrimStart('\uFEFF'));
        var value = doc.RootElement;
        IEnumerable<JsonElement> list = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : new[]{value};
        foreach (var item in list) {
            if(item.TryGetProperty("enabled",out var enabled) && enabled.ValueKind==JsonValueKind.False)
                throw new InvalidDataException("此书源已停用。");
            string url = item.GetProperty("bookSourceUrl").GetString()!;
            Transport.Https(url);
            string name = item.GetProperty("bookSourceName").GetString()!;
            if (string.IsNullOrWhiteSpace(name)) throw new InvalidDataException("缺少书源名称。");
            yield return new(url,name,item.TryGetProperty("bookSourceGroup",out var g)?g.ToString():"",item.GetRawText(),item.Clone());
        }
    }
    public string Rule(string section,string key="")
    {
        if (!Root.TryGetProperty(section,out var node)) return "";
        if (key == "") return node.ToString();
        if (node.ValueKind == JsonValueKind.String) {
            using var doc = JsonDocument.Parse(node.GetString()!);
            node = doc.RootElement.Clone();
        }
        return node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key,out var value)? value.ToString().Trim() : "";
    }
    public IEnumerable<(string Name,string Url)> Categories() =>
        Rule("exploreUrl").Split(["\n","&&"],StringSplitOptions.RemoveEmptyEntries)
            .Select(x=>x.Split("::",2,StringSplitOptions.TrimEntries)).Where(x=>x.Length==2).Select(x=>(x[0],x[1]));
}
public record Result(Source Source,string Name,string Author,string Link);

public class Online(HttpClient client, Func<string,string,string>? transform = null)
{
    static string Link(Source src,string baseUrl,string link)
    {
        if (string.IsNullOrWhiteSpace(link)) throw new InvalidDataException("书源缺少链接。");
        var origin = Transport.Https(src.Url);
        var target = Transport.Https(new Uri(Transport.Https(baseUrl),link).AbsoluteUri);
        if (origin.Authority != target.Authority) throw new InvalidDataException("书源指向其他站点，已停止。");
        return target.AbsoluteUri;
    }
    async Task<AngleSharp.Html.Dom.IHtmlDocument> Page(Source src,string url,CancellationToken token)
    {
        using var response = await client.GetAsync(Link(src,src.Url,url),HttpCompletionOption.ResponseHeadersRead,token);
        return new HtmlParser().ParseDocument(await Transport.Text(response,token));
    }
    public async Task Test(Source src,CancellationToken token)
    {
        using var page = await Page(src,src.Url,token);
        if (page.Body == null) throw new InvalidDataException("书源首页没有正文。");
    }
    static string Css(string s)
    {
        if (s.StartsWith("@css:",StringComparison.OrdinalIgnoreCase)) s=s[5..];
        if (s.StartsWith("class.")) return "."+s[6..];
        if (s.StartsWith("id.")) return "#"+s[3..];
        if (s.StartsWith("tag.")) return s[4..];
        return s;
    }
    string Field(IElement root,string rule)
    {
        if (rule == "") return "";
        var parts = rule.Split("@js:",2);
        var extract = Css(parts[0]);
        int i = extract.LastIndexOf('@');
        var attr = i<0 ? "text" : extract[(i+1)..];
        var selector = i<0 ? extract : extract[..i];
        var el = selector == "" ? root : root.QuerySelector(selector);
        string val = (attr == "text" ? el?.TextContent : el?.GetAttribute(attr))?.Trim() ?? "";
        if (parts.Length == 1) return val;
        if (transform == null) throw new InvalidDataException("此规则需要脚本转换。");
        return transform(val,parts[1]);
    }
    public async Task<Result[]> Search(Source src,string query,CancellationToken token,string? category=null)
    {
        var template = category ?? src.Rule("searchUrl");
        var path = template.Replace("{{key}}",Uri.EscapeDataString(query)).Replace("{{page}}","1");
        string url = Link(src,src.Url,path);
        using var page = await Page(src,url,token);
        string section = category == null || src.Rule("ruleExplore","bookList")=="" ? "ruleSearch":"ruleExplore";
        string Rule(string key) => src.Rule(section,key);
        return page.QuerySelectorAll(Css(Rule("bookList"))).Take(60)
            .Select(e=>new Result(src,Field(e,Rule("name")),Field(e,Rule("author")),Link(src,url,Field(e,Rule("bookUrl")))))
            .Where(x=>x.Name!="").ToArray();
    }
    public async Task<Book> Details(Result match,CancellationToken token)
    {
        var src = match.Source;
        string toc = match.Link;
        if (src.Rule("ruleBookInfo","tocUrl") is { Length: >0 } rule) {
            using var info = await Page(src,match.Link,token);
            toc = Link(src,match.Link,Field(info.Body!,rule));
        }
        using var page = await Page(src,toc,token);
        var chapters = page.QuerySelectorAll(Css(src.Rule("ruleToc","chapterList"))).Take(10000)
            .Select(e=>new Chapter(Field(e,src.Rule("ruleToc","chapterName")),[],
                Link(src,toc,Field(e,src.Rule("ruleToc","chapterUrl"))))).Where(c=>c.Title.Length>0).ToArray();
        if (chapters.Length == 0) throw new InvalidDataException("没有匹配到目录，请检查规则。");
        return new(Book.Key(match.Link),match.Name,match.Author,chapters,src.Url,match.Link);
    }
    public async Task<Chapter> Load(Source src,Chapter chapter,CancellationToken token)
    {
        using var page = await Page(src,chapter.Url,token);
        var selector = Css(src.Rule("ruleContent","content")).Split('@')[0];
        var root = page.QuerySelector(selector) ?? throw new InvalidDataException("正文规则没有匹配。");
        var lines = Import.Body(root);
        if (lines.Length == 0) throw new InvalidDataException("章节内容为空。");
        return chapter with { Paragraphs=lines };
    }
}