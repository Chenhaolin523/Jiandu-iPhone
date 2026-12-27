using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace ReadBox;

// One HTTP response owns its DOM or JSON tree. Only extraction rules are evaluated.
internal sealed class RulePage : IDisposable
{
    readonly IDocument? html;
    readonly JsonDocument? json;
    readonly Func<string,string,string>? transform;
    public Node Root {get;}
    public RulePage(string input,Func<string,string,string>? transform)
    {
        this.transform=transform;
        var trimmed=input.TrimStart('\uFEFF',' ','\r','\n','\t');
        if(trimmed.StartsWith('{') || trimmed.StartsWith('[')) {
            json=JsonDocument.Parse(trimmed);
            Root=new(this,null,json.RootElement);
        } else {
            html=new HtmlParser().ParseDocument(input);
            Root=new(this,html.DocumentElement,default);
        }
    }
    public void Dispose() {html?.Dispose();json?.Dispose();}
    public IEnumerable<Node> Items(string rule)
    {
        if(string.IsNullOrWhiteSpace(rule)) throw new InvalidDataException("未配置列表规则。");
        var result=Root.Select(rule.TrimStart('-','+'));
        return rule.StartsWith('-')?result.Reverse():result;
    }
    static List<string> Parts(string s,string separator)
    {
        var result=new List<string>();
        int start=0,depth=0;
        char quote='\0';
        for(int i=0;i<s.Length;i++) {
            if(s[i]=='\\') {i++;continue;}
            if(quote!='\0'){if(s[i]==quote) quote='\0';continue;}
            if(s[i] is '"' or '\''){quote=s[i];continue;}
            if(s[i] is '(' or '[') depth++;
            if(s[i] is ')' or ']') depth--;
            if(depth==0 && s.AsSpan(i).StartsWith(separator,StringComparison.Ordinal)){
                result.Add(s[start..i].Trim());
                i+=separator.Length-1;start=i+1;
            }
        }
        result.Add(s[start..].Trim());
        return result;
    }
    // Legado %% alternates matches, bounded by the first nonempty sequence.
    static IEnumerable<T> Weave<T>(List<List<T>> groups)
    {
        if(groups.Count==0) yield break;
        for(int i=0;i<groups[0].Count;i++)
            foreach(var group in groups) if(i<group.Count) yield return group[i];
    }
    public static string Replace(string input,string suffix)
    {
        if(suffix=="") return input;
        var parts=suffix.Split("##",StringSplitOptions.None);
        if(parts.Length>2 || parts[0].Length>512 || input.Length>1024*1024)
            throw new InvalidDataException("不支持此替换规则或文本过长。");
        var regex=new Regex(parts[0],RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(150));
        string replacement=parts.Length==2 ? parts[1]:"";
        if(replacement.Length>128 || replacement.Contains("$'") || replacement.Contains("$\u0060") ||
            replacement.Contains("$_")) throw new InvalidDataException("不支持此替换表达式。");
        int total=0;
        return regex.Replace(input,m=>{
            var value=m.Result(replacement);
            if((total+=value.Length)>2*1024*1024) throw new InvalidDataException("替换结果过长。");
            return value;
        },10000);
    }

    public sealed class Node(RulePage page,IElement? html,JsonElement data)
    {
        public string Field(string rule,bool content=false)
        {
            if(rule=="") return "";
            string[] js=rule.Split("@js:",2,StringSplitOptions.None);
            if(js[0]=="" || rule.Contains("<js>",StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("不支持独立脚本。");
            var pair=js[0].Split("##",2,StringSplitOptions.None);
            string result="";
            foreach(var alternative in Parts(pair[0],"||")) {
                IEnumerable<string> Values(string branch) {
                    var pieces=Parts(branch,"%%");
                    if(pieces.Count==1) return [Read(branch,content)];
                    var groups=pieces.Select(x=>Read(x,content,true).Split('\n',StringSplitOptions.RemoveEmptyEntries).ToList())
                        .Where(x=>x.Count!=0).ToList();
                    return Weave(groups);
                }
                var values=Parts(alternative,"&&").SelectMany(Values).Where(v=>v!="");
                result=string.Join("\n",values);
                if(result!="") break;
            }
            if(pair.Length==2) result=Replace(result,pair[1]);
            if(js.Length==2) result=page.transform?.Invoke(result,js[1]) ?? throw new InvalidDataException("此字段需要脚本转换。");
            return result.Trim();
        }
        string Read(string rule,bool content,bool many=false)
        {
            if(html==null) return string.Join("\n",JsonSelect(rule).Select(x=>x.ToString()));
            if(rule.StartsWith("@css:",StringComparison.OrdinalIgnoreCase)) rule=rule[5..];
            var tokens=Parts(rule.TrimStart('@'),"@");
            string last=tokens[^1];
            if(tokens.Count==1 && last is not ("text" or "ownText" or "textNodes" or "html" or "all"
                or "href" or "src" or "title" or "alt" or "value" or "data-src")) {
                tokens.Add("text");last="text";
            }
            var targets=HtmlSelect(tokens.Take(tokens.Count-1));
            string Get(IElement e)
            {
                if(content && last is "text" or "html" or "all") return string.Join("\n",Import.Body(e));
                var direct=e.ChildNodes.OfType<IText>().Select(t=>t.Data.Trim()).Where(s=>s!="");
                return last switch {
                    "text"=>e.TextContent.Trim(),
                    "ownText"=>string.Join(" ",direct),
                    "textNodes"=>string.Join("\n",direct),
                    "html"=>e.InnerHtml,"all"=>e.OuterHtml,
                    _=>e.GetAttribute(last)?.Trim()??""
                };
            }
            var found=targets.Select(Get).Where(x=>x!="");
            return content || many ? string.Join("\n",found) : found.FirstOrDefault()??"";
        }
        public IEnumerable<Node> Select(string rule)
        {
            foreach(var alternative in Parts(rule,"||")){
                var items=new List<Node>();
                foreach(string part in Parts(alternative,"&&")) {
                    var groups=Parts(part,"%%");
                    if(groups.Count>1) {
                        items.AddRange(Weave(groups.Select(x=>Select(x).ToList()).Where(x=>x.Count!=0).ToList()));
                        continue;
                    }
                    string s=part.StartsWith("@css:",StringComparison.OrdinalIgnoreCase)?part[5..]:part;
                    if(html==null) items.AddRange(JsonSelect(s).Select(x=>new Node(page,null,x)));
                    else items.AddRange(HtmlSelect(Parts(s.TrimStart('@'),"@")).Select(x=>new Node(page,x,default)));
                }
                if(items.Count!=0) return items;
            }
            return [];
        }
        IEnumerable<IElement> HtmlSelect(IEnumerable<string> steps)
        {
            IEnumerable<IElement> current=[html!];
            int depth=0;
            foreach(string step in steps) {
                if(step.Length==0) continue;
                if(++depth>24 || step.StartsWith('/') || step.StartsWith('$') || step.Contains("%%") || step.Contains("{{"))
                    throw new InvalidDataException("不支持此 HTML 规则。");
                var m=Regex.Match(step,@"(?:\.(-?\d+)|\[(-?\d+)\])$");
                string part=m.Success?step[..m.Index]:step;
                int? index=m.Success?int.Parse(m.Groups[1].Success?m.Groups[1].Value:m.Groups[2].Value):null;
                IEnumerable<IElement> Find(IElement element) {
                    if(part=="" || part=="children") return element.Children;
                    if(part.StartsWith("text.")) return element.QuerySelectorAll("*")
                        .Where(e=>e.ChildNodes.OfType<IText>().Any(t=>t.Data.Contains(part[5..],StringComparison.OrdinalIgnoreCase)));
                    var css=part.StartsWith("class.")?"."+part[6..]:part.StartsWith("id.")?"#"+part[3..]:
                        part.StartsWith("tag.")?part[4..]:part;
                    return element.QuerySelectorAll(css);
                }
                current=current.SelectMany(el=>{
                    var found=Find(el);
                    if(index is not int i) return found;
                    var array=found.ToArray();
                    if(i<0) i+=array.Length;
                    return i>=0 && i<array.Length?new[]{array[i]}:Array.Empty<IElement>();
                }).Take(12000).ToArray();
            }
            return current;
        }
        IEnumerable<JsonElement> JsonSelect(string rule)
        {
            if(rule.StartsWith("@json:",StringComparison.OrdinalIgnoreCase)) rule=rule[6..];
            if(rule.StartsWith('$')) rule=rule[1..];
            var current=new List<JsonElement>{data};
            int steps=0;
            while(rule.Length!=0) {
                var m=Regex.Match(rule,@"^(?:\.?([\p{L}\d_-]+)|\[(-?\d+|\*)\]|\[['""]([^'""]+)['""]\])");
                if(!m.Success || ++steps>32) throw new InvalidDataException("仅支持 JSON 字段、简单下标和 [*]。");
                rule=rule[m.Length..];
                var next=new List<JsonElement>();
                foreach(var node in current) {
                    if(m.Groups[2].Success && node.ValueKind==JsonValueKind.Array) {
                        if(m.Groups[2].Value=="*") next.AddRange(node.EnumerateArray());
                        else {
                            int index=int.Parse(m.Groups[2].Value);
                            if(index<0) index+=node.GetArrayLength();
                            if(index>=0 && index<node.GetArrayLength()) next.Add(node[index]);
                        }
                    } else if(!m.Groups[2].Success && node.ValueKind==JsonValueKind.Object &&
                        node.TryGetProperty(m.Groups[1].Value+m.Groups[3].Value,out var value)) next.Add(value);
                    if(next.Count>12000) throw new InvalidDataException("JSON 列表过大。");
                }
                current=next;
            }
            foreach(var item in current) {
                if(item.ValueKind==JsonValueKind.Array) {foreach(var child in item.EnumerateArray()) yield return child;}
                else if(item.ValueKind!=JsonValueKind.Null) yield return item;
            }
        }
    }
}