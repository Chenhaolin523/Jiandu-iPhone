using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace ReadBox;

public static class Transport
{
    static Transport()=>Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    public static HttpClient Client() {
        var handler=new HttpClientHandler {
            AllowAutoRedirect=false,
            UseCookies=false,
            AutomaticDecompression=DecompressionMethods.All,
            MaxConnectionsPerServer=8
        };
        var client=new HttpClient(handler) { Timeout=TimeSpan.FromSeconds(20) };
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
        await response.Content.LoadIntoBufferAsync(4 * 1024 * 1024).WaitAsync(token).ConfigureAwait(false);
        var bytes=await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        string? charset=response.Content.Headers.ContentType?.CharSet?.Trim('"','\'');
        if(string.IsNullOrWhiteSpace(charset) && response.Content.Headers.ContentType?.MediaType!="application/json") {
            var prefix=Encoding.ASCII.GetString(bytes,0,Math.Min(4096,bytes.Length));
            charset=System.Text.RegularExpressions.Regex.Match(prefix,
                """(?i)<meta\b[^>]*?\bcharset\s*=\s*["']?([\w.-]+)""",System.Text.RegularExpressions.RegexOptions.None,TimeSpan.FromMilliseconds(100)).Groups[1].Value;
        }
        var lower=charset?.ToLowerInvariant();
        if(lower is "gbk" or "gb2312" or "gb_2312-80" or "gb18030" or "cp936")
            return Encoding.GetEncoding(54936).GetString(bytes);
        if(string.IsNullOrEmpty(lower) || lower is "utf-8" or "utf8")
            return Encoding.UTF8.GetString(bytes);
        return await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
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


public enum SearchScope { All, Title, Author }
public enum SourceStatus { Reachable, Invalid, Review, Disabled }
public record SourceCheck(Source Source,SourceStatus Status,string Reason);
public record Result(Source Source,string Name,string Author,string Link,string Intro="")
{
    public bool Matches(string query,SearchScope scope)=>scope switch {
        SearchScope.Title=>string.IsNullOrWhiteSpace(query) || Name.Contains(query,StringComparison.OrdinalIgnoreCase),
        SearchScope.Author=>string.IsNullOrWhiteSpace(query) || Author.Contains(query,StringComparison.OrdinalIgnoreCase),
        _=>true
    };
}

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
    async Task<(string Text,string Url)> Page(Source src,string url,CancellationToken token,string? form=null)
    {
        // ResponseHeadersRead only enforces HttpClient.Timeout until the headers arrive.
        // Keep each page bounded through its body, including when running the offline queue.
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(client.Timeout);
        token=deadline.Token;
        string current=Link(src,src.Url,url);
        for(int hop=0;hop<=5;hop++) {
            using var request=new HttpRequestMessage(form==null?HttpMethod.Get:HttpMethod.Post,current);
            if(form!=null) {
                request.Content=new ByteArrayContent(Encoding.ASCII.GetBytes(form));
                request.Content.Headers.ContentType=new("application/x-www-form-urlencoded");
            }
            using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,token).ConfigureAwait(false);
            if((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is {} location) {
                current=Link(src,current,location.OriginalString);
                if((int)response.StatusCode is 301 or 302 or 303) form=null;
                continue;
            }
            return (await Transport.Text(response,token).ConfigureAwait(false),current);
        }
        throw new InvalidDataException("书源重定向过多。");
    }
    public async Task Test(Source src,CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace((await Page(src,src.Url,token).ConfigureAwait(false)).Text)) throw new InvalidDataException("书源首页为空。");
    }
    async Task<SourceCheck> Probe(Source s,CancellationToken token)
    {
        if(!s.Enabled) return new(s,SourceStatus.Disabled,"已停用");
        if(s.Block is string blocked)
            return new(s,blocked==s.MissingRules
                ?SourceStatus.Invalid:SourceStatus.Review,blocked);

        bool hasCategories=s.Categories().Any();
        bool search=s.Rule("searchUrl")!="";
        string? problem=search?SearchError(s,"测试"):null;
        if(!hasCategories && (!search || problem!=null))
            return new(s,SourceStatus.Review,problem??"无法解析发现入口");
        var request=search && problem==null?SearchRequest(s.Rule("searchUrl"),"测试")
            :SearchRequest(s.Categories().First().Url,"测试");
        try {
            var page=await Page(s,request.Url,token,request.Form).ConfigureAwait(false);
            if(string.IsNullOrWhiteSpace(page.Text)) return new(s,SourceStatus.Review,"入口返回空内容");
            return new(s,SourceStatus.Reachable,search && problem==null?"搜索入口可访问":"发现入口可访问");
        } catch(HttpRequestException ex) when(ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) {
            // A missing home page alone says nothing about a working search or discovery endpoint.
            var reason=$"入口 HTTP {(int)ex.StatusCode!}";
            if(hasCategories || s.Rule("loginUrl")!="" || s.Rule("header")!="" ||
               Link(s,s.Url,request.Url)==Transport.Https(s.Url).AbsoluteUri)
                return new(s,SourceStatus.Review,reason);
            try {await Test(s,token).ConfigureAwait(false);}
            catch(HttpRequestException home) when(home.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) {
                return new(s,SourceStatus.Invalid,$"{reason}，首页 HTTP {(int)home.StatusCode!}");
            }
            return new(s,SourceStatus.Review,reason);
        }
    }
    public async Task<SourceCheck> CheckOne(Source s,CancellationToken token)
    {
        try {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            return await Probe(s,timeout.Token).ConfigureAwait(false);
        } catch(OperationCanceledException) when(!token.IsCancellationRequested) {
            return new(s,SourceStatus.Review,"连接超时");
        } catch(HttpRequestException ex) {
            string reason=ex.StatusCode is {} code?$"HTTP {(int)code}":"网络连接失败";
            return new(s,SourceStatus.Review,reason);
        } catch(Exception ex) when(ex is not OperationCanceledException) {
            return new(s,SourceStatus.Review,ex.Message);
        }
    }
    public async Task<SourceCheck[]> CheckAll(IReadOnlyList<Source> sources,CancellationToken token,Action<int,int>? onProgress=null)
    {
        token.ThrowIfCancellationRequested();
        var results=new SourceCheck[sources.Count];
        int done=0;
        await Parallel.ForEachAsync(Enumerable.Range(0,sources.Count),
            new ParallelOptions {MaxDegreeOfParallelism=16,CancellationToken=token},async (i,ct)=>{
                results[i]=await CheckOne(sources[i],ct).ConfigureAwait(false);
                onProgress?.Invoke(Interlocked.Increment(ref done),sources.Count);
            }).ConfigureAwait(false);
        return results;
    }
    // Only declarative GET / form POST options. Never relay source cookies, scripts or arbitrary headers.
    static (string Url,string? Form) SearchRequest(string raw,string query)
    {
        string? form=null;
        Encoding encoding=Encoding.UTF8;
        var delimiter=System.Text.RegularExpressions.Regex.Match(raw,@",\s*\{(?!\{)",
            System.Text.RegularExpressions.RegexOptions.None,TimeSpan.FromMilliseconds(100));
        if(delimiter.Success) {
            int comma=delimiter.Index;
            using var doc=JsonDocument.Parse(raw[(comma+1)..]);
            var options=doc.RootElement;
            foreach(var prop in options.EnumerateObject()) {
                if(prop.Name is "method" or "body" or "charset") continue;
                if(prop.Name=="webView" && prop.Value.ValueKind==JsonValueKind.False) continue;
                if(prop.Name=="headers" && ((prop.Value.ValueKind==JsonValueKind.Object && !prop.Value.EnumerateObject().Any()) ||
                    (prop.Value.ValueKind==JsonValueKind.String && prop.Value.GetString()?.Trim() is "" or "{}"))) continue;
                throw new InvalidDataException("尚不支持此搜索参数："+prop.Name);
            }
            string Value(string key)=>options.TryGetProperty(key,out var node)?node.ToString().Trim():"";
            int codepage=Value("charset").ToLowerInvariant() switch {
                "" or "utf-8" or "utf8"=>65001,"gb2312" or "gbk"=>936,"gb18030"=>54936,
                _=>throw new InvalidDataException("暂不支持这个书源的查询编码。")
            };
            encoding=Encoding.GetEncoding(codepage,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback);
            var method=Value("method").ToUpperInvariant();
            var body=Value("body");
            if(method=="POST" && body.Contains('=') && body.Contains("{{key}}") && !body.StartsWith('{') && body.Length<16384)
                form=body;
            else if(method is not ("" or "GET") || body!="") throw new InvalidDataException("仅支持 GET 或表单搜索。");
            raw=raw[..comma].Trim();
        }
        string Encode(string text) {
            var result=new StringBuilder();
            foreach(byte b in encoding.GetBytes(text)) {
                if(char.IsAsciiLetterOrDigit((char)b) || "-_.~".Contains((char)b)) result.Append((char)b);
                else result.Append('%').Append(b.ToString("X2"));
            }
            return result.ToString();
        }
        string Expand(string value) {
            var template=value.Replace("{{key}}",Encode(query)).Replace("{{page}}","1")
                .Replace("{{page-1}}","0").Replace("{{page+1}}","2");
            if(template.Contains("{{") || template.Contains("<js>",StringComparison.OrdinalIgnoreCase) ||
                template.Contains("@js:",StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("搜索依赖动态脚本。");
            return System.Text.RegularExpressions.Regex.Replace(template,@"[^\x21-\x7E]+",m=>Encode(m.Value),
                System.Text.RegularExpressions.RegexOptions.None,TimeSpan.FromMilliseconds(100));
        }
        return (Expand(raw),form==null?null:Expand(form));
    }
    public static string? SearchError(Source src,string query)
    {
        try {
            var raw=src.Rule("searchUrl");
            if(string.IsNullOrWhiteSpace(raw)) return "未配置搜索规则。";
            var req=SearchRequest(raw,query);
            Link(src,src.Url,req.Url);
            return null;
        } catch(Exception ex) { return ex.Message; }
    }
    public async Task<Result[]> Search(Source src,string query,CancellationToken token,string? category=null)
    {
        var req=SearchRequest(category??src.Rule("searchUrl"),query);
        var (text,finalUrl)=await Page(src,req.Url,token,req.Form).ConfigureAwait(false);
        using var page=new RulePage(text,transform);
        string section=category==null || src.Rule("ruleExplore","bookList")=="" ? "ruleSearch":"ruleExplore";
        string Rule(string key)=>src.Rule(section,key);
        var matches=new List<Result>();
        foreach(var e in page.Items(Rule("bookList")).Take(60)) {
            token.ThrowIfCancellationRequested();
            var title=e.Field(Rule("name"));
            var href=e.Field(Rule("bookUrl"));
            if(title.Length==0 || href.Length==0) continue;
            string author="",intro="";
            try {author=e.Field(Rule("author"));} catch(InvalidDataException) {}
            try {intro=e.Field(Rule("intro"));} catch(InvalidDataException) {}
            matches.Add(new(src,title,author,Link(src,finalUrl,href),intro));
        }
        return matches.ToArray();
    }
    // Bulk work passes a pace, so that even a chapter of many pages asks the site slowly.
    public async Task<Book> Details(Result match,CancellationToken token,Func<CancellationToken,Task>? pace=null)
    {
        Task Turn()=>pace?.Invoke(token)??Task.CompletedTask;
        var src=match.Source;
        string toc=match.Link,name=match.Name,author=match.Author,intro=match.Intro;
        string tocRule=src.Rule("ruleBookInfo","tocUrl");
        string introRule=src.Rule("ruleBookInfo","intro");
        string authorRule=src.Rule("ruleBookInfo","author");
        string nameRule=src.Rule("ruleBookInfo","name");
        void ExtractInfo(RulePage.Node root) {
            if(name.Length==0 && nameRule.Length>0) try {var n=root.Field(nameRule);if(n.Length>0) name=n;} catch(InvalidDataException) {}
            if(author.Length==0 && authorRule.Length>0) try {var a=root.Field(authorRule);if(a.Length>0) author=a;} catch(InvalidDataException) {}
            if(introRule.Length>0) try {var i=root.Field(introRule);if(i.Length>0) intro=i;} catch(InvalidDataException) {}
        }
        if (tocRule.Length>0) {
            await Turn();
            var detail=await Page(src,match.Link,token);
            using var info = new RulePage(detail.Text,transform);
            ExtractInfo(info.Root);
            toc = Link(src,detail.Url,info.Root.Field(tocRule));
        }
        var chapters=new List<Chapter>();
        var seen=new HashSet<string>();
        var fetched=new HashSet<string>();
        while(fetched.Add(toc)) {
            if(fetched.Count>120) throw new InvalidDataException("目录超过 120 页，已停止，未覆盖原目录。");
            await Turn();
            var result=await Page(src,toc,token);
            toc=result.Url;
            using var page=new RulePage(result.Text,transform);
            if(fetched.Count==1 && tocRule.Length==0) ExtractInfo(page.Root);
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
        return new(Book.Key(match.Link),name,author,chapters.ToArray(),src.Url,match.Link,Intro:intro);
    }
    public async Task<Chapter> Load(Source src,Chapter chapter,CancellationToken token,Func<CancellationToken,Task>? pace=null)
    {
        var lines=new List<string>();
        string url=chapter.Url;
        var seen=new HashSet<string>();
        while(seen.Add(url)) {
            if (seen.Count>12) throw new InvalidDataException("章节分页超过 12 页，未保存不完整的章节。");
            if(pace!=null) await pace(token);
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