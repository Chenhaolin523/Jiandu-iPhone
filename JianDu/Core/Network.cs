using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace ReadBox;

public static class Transport
{
    static Transport()=>Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    public static HttpClient Client() {
        var client=new HttpClient(new HttpClientHandler { AllowAutoRedirect=false, UseCookies=false })
            { Timeout=TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ReadBox/1.0 (iOS)");
        return client;
    }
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
        var bytes=await response.Content.ReadAsByteArrayAsync(token);
        string? charset=response.Content.Headers.ContentType?.CharSet?.Trim('"','\'');
        if(string.IsNullOrWhiteSpace(charset) && response.Content.Headers.ContentType?.MediaType!="application/json") {
            var prefix=Encoding.ASCII.GetString(bytes,0,Math.Min(4096,bytes.Length));
            charset=System.Text.RegularExpressions.Regex.Match(prefix,
                """(?i)<meta\b[^>]*?\bcharset\s*=\s*["']?([\w.-]+)""",System.Text.RegularExpressions.RegexOptions.None,TimeSpan.FromMilliseconds(100)).Groups[1].Value;
        }
        if(charset?.ToLowerInvariant() is "gbk" or "gb2312" or "gb_2312-80" or "gb18030" or "cp936")
            return Encoding.GetEncoding(54936).GetString(bytes);
        return await response.Content.ReadAsStringAsync(token);
    }
}

public sealed class Dav(HttpClient client)
{
    public bool DownloadOnly {get;private set;}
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
        DownloadOnly=false;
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
            if (response.Headers.ETag is not { IsWeak:false } tag || tag.Tag=="*") {
                DownloadOnly=true;
                return merged;
            }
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


public record Result(Source Source,string Name,string Author,string Link);

public class Online(HttpClient client, Func<string,string,string>? transform = null)
{
    static bool SameSite(Uri origin,Uri target) {
        if(origin.Port!=target.Port) return false;
        if(origin.IdnHost==target.IdnHost) return true;
        if(origin.HostNameType!=UriHostNameType.Dns || target.HostNameType!=UriHostNameType.Dns) return false;
        return "www."+origin.IdnHost==target.IdnHost || origin.IdnHost=="www."+target.IdnHost;
    }
    static string Link(Source src,string baseUrl,string link)
    {
        if (!src.Runnable) throw new InvalidDataException(src.Report);
        if (string.IsNullOrWhiteSpace(link) || link.Contains("{{") || link.Contains(",{") ||
            link.Contains("@js:",StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("链接为空或需要动态 URL 规则。");
        var origin = Transport.Https(src.Url);
        var target = Transport.Https(new Uri(Transport.Https(baseUrl),link).AbsoluteUri);
        if (!SameSite(origin,target)) throw new InvalidDataException("书源指向其他站点，已停止。");
        return target.AbsoluteUri;
    }
    async Task<(string Text,string Url)> Page(Source src,string url,CancellationToken token)
    {
        string current=Link(src,src.Url,url);
        for(int hop=0;hop<=5;hop++) {
            using var response=await client.GetAsync(current,HttpCompletionOption.ResponseHeadersRead,token);
            if((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is {} location) {
                current=Link(src,current,location.OriginalString);
                continue;
            }
            return (await Transport.Text(response,token),current);
        }
        throw new InvalidDataException("书源重定向过多。");
    }
    public async Task Test(Source src,CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace((await Page(src,src.Url,token)).Text)) throw new InvalidDataException("书源首页为空。");
    }
    static string Expand(string raw,string query,int page=1)=>raw.Replace("{{key}}",Uri.EscapeDataString(query))
        .Replace("{{page}}",page.ToString()).Replace("{{page-1}}",(page-1).ToString()).Replace("{{page+1}}",(page+1).ToString());
    public async Task<Result[]> Search(Source src,string query,CancellationToken token,string? category=null)
    {
        var url=Link(src,src.Url,Expand(category??src.Rule("searchUrl"),query));
        var (text,finalUrl)=await Page(src,url,token);
        return await Task.Run(()=>{
            using var page=new RulePage(text,transform);
            string section=category==null || src.Rule("ruleExplore","bookList")=="" ? "ruleSearch":"ruleExplore";
            string Rule(string key)=>src.Rule(section,key);
            var matches=new List<Result>();
            foreach(var e in page.Items(Rule("bookList")).Take(60)) {
                token.ThrowIfCancellationRequested();
                var title=e.Field(Rule("name"));
                var href=e.Field(Rule("bookUrl"));
                if(title.Length==0 || href.Length==0) continue;
                matches.Add(new(src,title,e.Field(Rule("author")),Link(src,finalUrl,href)));
            }
            return matches.ToArray();
        },token);
    }
    public async Task<Book> Details(Result match,CancellationToken token)
    {
        var src=match.Source;
        string toc=match.Link;
        if (src.Rule("ruleBookInfo","tocUrl") is { Length: >0 } rule) {
            var detail=await Page(src,match.Link,token);
            using var info = new RulePage(detail.Text,transform);
            toc = Link(src,detail.Url,info.Root.Field(rule));
        }
        var chapters=new List<Chapter>();
        var seen=new HashSet<string>();
        var fetched=new HashSet<string>();
        while(fetched.Add(toc)) {
            if(fetched.Count>12) throw new InvalidDataException("目录超过 12 页，已停止，未覆盖原目录。");
            var result=await Page(src,toc,token);
            toc=result.Url;
            using var page=new RulePage(result.Text,transform);
            string list=src.Rule("ruleToc","chapterList");
            foreach(var item in page.Items(list.TrimStart('-','+'))) {
                token.ThrowIfCancellationRequested();
                string title=item.Field(src.Rule("ruleToc","chapterName")),href=item.Field(src.Rule("ruleToc","chapterUrl"));
                if(title=="" || href=="") continue;
                string url=Link(src,toc,href);
                if(seen.Add(url)) chapters.Add(new(title,[],url));
                if(chapters.Count>10000) throw new InvalidDataException("目录超过一万章。");
            }
            var next=page.Root.Field(src.Rule("ruleToc","nextTocUrl"));
            if(string.IsNullOrEmpty(next)) break;
            toc=Link(src,toc,next);
        }
        if(src.Rule("ruleToc","chapterList").StartsWith('-')) chapters.Reverse();
        if(chapters.Count==0) throw new InvalidDataException("没有匹配到目录，请检查规则。");
        return new(Book.Key(match.Link),match.Name,match.Author,chapters.ToArray(),src.Url,match.Link);
    }
    public async Task<Chapter> Load(Source src,Chapter chapter,CancellationToken token)
    {
        var lines=new List<string>();
        string url=chapter.Url;
        var seen=new HashSet<string>();
        while(seen.Add(url)) {
            if (seen.Count>12) throw new InvalidDataException("章节分页超过 12 页，未保存不完整的章节。");
            var result=await Page(src,url,token);
            url=result.Url;
            using var page=new RulePage(result.Text,transform);
            var raw=page.Root.Field(src.Rule("ruleContent","content"),true);
            var replacement=src.Rule("ruleContent","replaceRegex");
            if(replacement!="") raw=RulePage.Replace(raw,replacement.TrimStart('#'));
            if(raw.Length==0) throw new InvalidDataException("正文规则没有匹配。");
            lines.AddRange(raw.Split('\n',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries)
                .SelectMany(Import.SplitLong));
            string next=page.Root.Field(src.Rule("ruleContent","nextContentUrl"));
            if(next=="") break;
            url=Link(src,url,next);
        }
        if(lines.Count==0) throw new InvalidDataException("章节内容为空。");
        return chapter with {Paragraphs=lines.ToArray()};
    }
}