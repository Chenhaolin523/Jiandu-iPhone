using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace ReadBox;

public record Source(string Url,string Name,string Group,string Json,JsonElement Root)
{
    public static IEnumerable<Source> Parse(string text)
    {
        using var doc=JsonDocument.Parse(text.TrimStart('\uFEFF'));
        IEnumerable<JsonElement> all=doc.RootElement.ValueKind==JsonValueKind.Array?
            doc.RootElement.EnumerateArray():[doc.RootElement];
        foreach(var item in all) {
            if(item.ValueKind!=JsonValueKind.Object) throw new InvalidDataException("书源应为 JSON 对象。");
            string Get(string k)=>item.TryGetProperty(k,out var v) && v.ValueKind==JsonValueKind.String?v.GetString()!.Trim():"";
            var url=Get("bookSourceUrl");
            if(url=="" || Get("bookSourceName")=="") throw new InvalidDataException("缺少书源名称或网址。");
            yield return new(url,Get("bookSourceName"),Get("bookSourceGroup"),item.GetRawText(),item.Clone());
        }
    }
    static readonly Dictionary<string,string> Legacy=new() {
        ["searchUrl"]="ruleSearchUrl",["exploreUrl"]="ruleFindUrl",
        ["ruleSearch.bookList"]="ruleSearchList",["ruleSearch.name"]="ruleSearchName",
        ["ruleSearch.author"]="ruleSearchAuthor",["ruleSearch.bookUrl"]="ruleSearchNoteUrl",
        ["ruleSearch.intro"]="ruleSearchIntroduce",
        ["ruleExplore.bookList"]="ruleFindList",["ruleExplore.name"]="ruleFindName",
        ["ruleExplore.author"]="ruleFindAuthor",["ruleExplore.bookUrl"]="ruleFindNoteUrl",
        ["ruleExplore.intro"]="ruleFindIntroduce",
        ["ruleBookInfo.name"]="ruleBookName",["ruleBookInfo.author"]="ruleBookAuthor",
        ["ruleBookInfo.intro"]="ruleIntroduce",
        ["ruleBookInfo.tocUrl"]="ruleChapterUrl",["ruleToc.chapterList"]="ruleChapterList",
        ["ruleToc.chapterName"]="ruleChapterName",["ruleToc.chapterUrl"]="ruleContentUrl",
        ["ruleToc.nextTocUrl"]="ruleChapterUrlNext",["ruleContent.content"]="ruleBookContent",
        ["ruleContent.nextContentUrl"]="ruleContentUrlNext",["ruleContent.replaceRegex"]="ruleBookContentReplace"
    };
    public bool Old=>!Root.TryGetProperty("ruleSearch",out _) &&
        (Root.TryGetProperty("ruleSearchList",out _) || Root.TryGetProperty("ruleBookContent",out _));
    static string ConvertLegacy(string raw,string section,string key)
    {
        string value=raw.Trim();
        if(key=="") return value.Replace("searchKey","{{key}}").Replace("searchPage","{{page}}");
        if(section=="ruleContent" && key=="content" && value.StartsWith('$') && !value.StartsWith("$."))
            value=value[1..];
        if(value.StartsWith("@css:",StringComparison.OrdinalIgnoreCase) || value.StartsWith('/') ||
           value.Contains("@js:",StringComparison.OrdinalIgnoreCase) || value.Contains("<js>",StringComparison.OrdinalIgnoreCase)) return value;
        // Keep a leading CSS id intact. In a legacy replacement, # separates pattern and replacement.
        var start=value.StartsWith('#') && !value.StartsWith("##") && key!="replaceRegex" ? 1:0;
        int hash=value.IndexOf('#',start);
        var selector=hash<0?value:value[..hash];
        string suffix=hash<0?"":value[hash..];
        if(!suffix.Contains("##")) suffix=suffix.Replace("#","##");
        if(!selector.Contains("||")) selector=selector.Replace("|","||");
        if(!selector.Contains("&&") && !selector.Contains("http")) selector=selector.Replace("&","&&");
        return selector+suffix;
    }
    public string Rule(string section,string key="")
    {
        if (!Root.TryGetProperty(section,out var node)) {
            if(!Old || !Legacy.TryGetValue(section+(key==""?"":"."+key),out var field) || !Root.TryGetProperty(field,out var legacy)) return "";
            return ConvertLegacy(legacy.ToString(),section,key);
        }
        if(key=="") return node.ToString().Trim();
        if(node.ValueKind==JsonValueKind.String) {
            try {using var obj=JsonDocument.Parse(node.GetString()!);node=obj.RootElement.Clone();}
            catch(JsonException) {return "";}
        }
        return node.ValueKind==JsonValueKind.Object && node.TryGetProperty(key,out var value)?value.ToString().Trim():"";
    }
    public bool Enabled=>!new[]{"false","0"}.Contains(Rule(Old?"enable":"enabled"),StringComparer.OrdinalIgnoreCase);
    public Source Toggle()
    {
        string field=Old?"enable":"enabled";
        using var buffer=new MemoryStream();
        using(var writer=new Utf8JsonWriter(buffer)) {
            writer.WriteStartObject();
            foreach(var prop in Root.EnumerateObject()) if(prop.Name!=field) prop.WriteTo(writer);
            writer.WriteBoolean(field,!Enabled);
            writer.WriteEndObject();
        }
        return Parse(Encoding.UTF8.GetString(buffer.ToArray())).Single();
    }
    public bool ExploreEnabled=>!new[]{"false","0"}.Contains(Rule("enabledExplore"),StringComparer.OrdinalIgnoreCase);
    public string? MissingRules {
        get {
            if(Rule("searchUrl")=="" && (!ExploreEnabled || Rule("exploreUrl")=="")) return "缺少搜索和发现入口";
            if(Rule("ruleToc","chapterList")==""||Rule("ruleContent","content")=="") return "缺少目录或正文规则";
            return null;
        }
    }
    public string? Block {
        get {
            if(!Enabled) return "已停用";
            if (Rule("bookSourceType").ToLowerInvariant() is not ("" or "0" or "text" or "default"))
                return "非文字书源";
            if(!Uri.TryCreate(Url,UriKind.Absolute,out var site)||site.Scheme!="https"||site.UserInfo!="")
                return "不是可请求的 HTTPS 网址";
            if(MissingRules is string missing) return missing;
            foreach(var required in new[]{Rule("ruleToc","chapterList"),Rule("ruleContent","content")}) {
                var part=required.TrimStart('-','+');
                if(part.StartsWith("@xpath:",StringComparison.OrdinalIgnoreCase)||part.StartsWith("//")) return "主规则依赖 XPath";
                if(part.StartsWith("@js:",StringComparison.OrdinalIgnoreCase)||part.StartsWith("<js>",StringComparison.OrdinalIgnoreCase)) return "主规则依赖脚本";
            }
            return null;
        }
    }
    public bool Runnable=>Block==null;
    public string Report {
        get {
            if(Block is {} reason) return "仅保存，"+reason;
            var reasons=new List<string>();
            if(Old) reasons.Add("2.0 字段转换");
            if(Json.Contains("@js:",StringComparison.OrdinalIgnoreCase)||Json.Contains("<js>",StringComparison.OrdinalIgnoreCase)
               ||Rule("jsLib")!="") reasons.Add("脚本");
            if(Json.Contains("@xpath:",StringComparison.OrdinalIgnoreCase)||Json.Contains("\"//")) reasons.Add("XPath");
            if(Rule("loginUrl")!="" || Rule("header")!="" || Rule("searchUrl").Contains(",{")) reasons.Add("登录或请求参数");
            if(Rule("searchUrl")!="" && (Rule("ruleSearch","bookList")==""||Rule("ruleSearch","name")==""||Rule("ruleSearch","bookUrl")==""))
                reasons.Add("搜索字段不全");
            return reasons.Count==0?"规则待实测":"需核对，"+string.Join("、",reasons);
        }
    }
    public IEnumerable<(string Name,string Url)> Categories()
    {
        var str=Rule("exploreUrl");
        if(!Runnable || !ExploreEnabled) return [];
        if(str.StartsWith('[')) {
            try {
                using var doc=JsonDocument.Parse(str);
                return doc.RootElement.EnumerateArray().Where(i=>i.ValueKind==JsonValueKind.Object &&
                    i.TryGetProperty("title",out _) && i.TryGetProperty("url",out _))
                    .Select(e=>(e.GetProperty("title").ToString(),e.GetProperty("url").ToString()))
                    .Where(x=>x.Item1!="" && x.Item2!="").ToArray();
            } catch(JsonException){return [];}
        }
        return str.Split(["\n","&&"],StringSplitOptions.RemoveEmptyEntries)
            .Select(x=>x.Split("::",2,StringSplitOptions.TrimEntries)).Where(x=>x.Length==2).Select(x=>(x[0],x[1]));
    }
}

public record SourcePackage(Source[] Items,string[] Errors,int Duplicates)
{
    const int Limit=16*1024*1024;
    public static async Task<SourcePackage> Download(HttpClient client,string link,CancellationToken ct)
    {
        Uri uri=Transport.Https(link.Trim());
        for(int hop=0;hop<=5;hop++) {
            using var response=await client.GetAsync(uri,HttpCompletionOption.ResponseHeadersRead,ct).ConfigureAwait(false);
            if((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is {} location) {
                uri=Transport.Https(new Uri(uri,location).AbsoluteUri);
                continue;
            }
            response.EnsureSuccessStatusCode();
            if(response.Content.Headers.ContentLength>Limit) throw new InvalidDataException("书源文件超过 16 MB。");
            await using var stream=await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var buffer=new MemoryStream();
            var chunk=new byte[32768];
            int size;
            while((size=await stream.ReadAsync(chunk,ct).ConfigureAwait(false))>0) {
                if(buffer.Length+size>Limit) throw new InvalidDataException("书源文件超过 16 MB。");
                buffer.Write(chunk,0,size);
            }
            try {
                byte[] raw=buffer.ToArray();
                string decoded;
                try {decoded=new UTF8Encoding(false,true).GetString(raw);}
                catch(DecoderFallbackException) {decoded=Encoding.GetEncoding(54936).GetString(raw);}
                return await Task.Run(()=>Inspect(decoded),ct).ConfigureAwait(false);
            } catch(JsonException) { throw new InvalidDataException("链接未返回有效的书源 JSON，请使用文件直链。"); }
        }
        throw new InvalidDataException("书源链接重定向次数过多。");
    }
    public static SourcePackage Read(string path)
    {
        if(!path.EndsWith(".zip",StringComparison.OrdinalIgnoreCase)) {
            if(new FileInfo(path).Length>Limit) throw new InvalidDataException("请选择 16 MB 以内的书源文件。");
            return Inspect(File.ReadAllText(path));
        }
        using var zip=ZipFile.OpenRead(path);
        var matches=zip.Entries.Where(x=>x.Name.Equals("bookSource.json",StringComparison.OrdinalIgnoreCase)
            || x.Name.Equals("bookSources.json",StringComparison.OrdinalIgnoreCase)).ToList();
        if(matches.Count!=1 || matches[0].Length>Limit) throw new InvalidDataException("备份中需要唯一的 bookSource.json 或 bookSources.json，最大 16 MB。");
        using var input=matches[0].Open();
        var data=new byte[matches[0].Length];input.ReadExactly(data);
        if(input.ReadByte()!=-1) throw new InvalidDataException("备份长度不符。");
        return Inspect(Encoding.UTF8.GetString(data));
    }
    public static SourcePackage Inspect(string text)
    {
        using var doc=JsonDocument.Parse(text.TrimStart('\uFEFF'));
        IEnumerable<JsonElement> all=doc.RootElement.ValueKind==JsonValueKind.Array ? doc.RootElement.EnumerateArray() : [doc.RootElement];
        var found=new Dictionary<string,Source>();
        var errors=new List<string>();
        int duplicates=0,index=0;
        foreach(var element in all) {
            if(++index>5000) throw new InvalidDataException("一次最多检查 5000 条，请拆分文件。");
            try {
                if(element.ValueKind!=JsonValueKind.Object) throw new InvalidDataException("需要单个书源对象。");
                var source=Source.Parse(element.GetRawText()).Single();
                if(!found.TryAdd(source.Url,source)) duplicates++;
            } catch(InvalidDataException ex) {errors.Add($"第 {index} 条，{ex.Message}");}
        }
        return new(found.Values.ToArray(),errors.ToArray(),duplicates);
    }
    public static string Export(IEnumerable<Source> sources) => "["+string.Join(",\n",sources.Select(s=>s.Json))+"]";
}