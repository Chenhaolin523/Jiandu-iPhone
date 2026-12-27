using System.IO.Compression;
using System.Net;
using ReadBox;

static class SourceChecks
{
    public static async Task Run(string folder,Action<bool,string> check)
    {
        const string example="""
        {
          "bookSourceName":"离线示例","bookSourceUrl":"https://fixture.invalid","bookSourceType":0,
          "searchUrl":"/search?q={{key}}&p={{page}}",
          "exploreUrl":"[{\"title\":\"推荐\",\"url\":\"/hot\"}]",
          "ruleSearch":{"bookList":"class.results@tag.li","name":"tag.a.0@text##^书名：","author":"span[-1]@ownText","bookUrl":"tag.a.0@href"},
          "ruleBookInfo":{"tocUrl":"id.toc@href"},
          "ruleToc":{"chapterList":"-class.items@tag.a","chapterName":"text","chapterUrl":"href","nextTocUrl":".next@href"},
          "ruleContent":{"content":"#missing@text||id.main@html","nextContentUrl":"a.next@href","replaceRegex":"##尾注##"},
          "extra":{"unknown":[3,true,"原始字段"]}
        }
        """;
        var mixed=SourcePackage.Inspect($"[{example},{example},null,[],{{}}]");
        var source=mixed.Items.Single();
        check(mixed.Duplicates==1 && mixed.Errors.Length==3 && source.Runnable,"混合导入逐项检查，拒绝嵌套数组并按网址去重");
        check(source.Categories().Single()==("推荐","/hot"),"JSON 格式发现分类");
        var disabled=source.Toggle();
        check(!disabled.Enabled && !disabled.Runnable && disabled.Toggle().Enabled,"停用、启用和恢复");
        using(var db=new Library(":memory:")) {
            db.SaveSources([disabled]);
            var restored=SourcePackage.Inspect(SourcePackage.Export(db.Sources())).Items.Single();
            check(!restored.Enabled && restored.Root.GetProperty("extra").GetProperty("unknown")[2].GetString()=="原始字段","SQLite 保存、导出、重新导入保留扩展字段");
        }
        var zipPath=Path.Combine(folder,"android.zip");
        using(var file=ZipFile.Open(zipPath,ZipArchiveMode.Create)) {
            file.CreateEntry("bookshelf.json");
            using var writer=new StreamWriter(file.CreateEntry("backup/bookSource.json").Open());
            writer.Write("\uFEFF"+example);
        }
        check(SourcePackage.Read(zipPath).Items.Single().Url==source.Url,"从阅读备份 ZIP 单独读取 bookSource.json");
        var legacy=SourcePackage.Inspect("""
        {"bookSourceUrl":"https://fixture.invalid","bookSourceName":"旧格式","enable":true,
        "ruleSearchUrl":"/search?q=searchKey&p=searchPage","ruleSearchList":"li","ruleSearchName":"a@text",
        "ruleSearchNoteUrl":"a@href","ruleChapterUrl":"#toc@href","ruleChapterList":"a","ruleChapterName":"text",
        "ruleContentUrl":"href","ruleBookContent":"#main@text"}
        """).Items.Single();
        check(legacy.Old && legacy.Runnable && !legacy.Toggle().Enabled && legacy.Rule("searchUrl")==source.Rule("searchUrl")
            && legacy.Rule("ruleContent","content")=="#main@text","旧版平铺字段、启用状态和搜索变量转换");
        check(!SourcePackage.Inspect(example.Replace("https:","http:")).Items.Single().Runnable,"明文书源仅保存");
        using var client=new HttpClient(new Fake((req,ct)=>{
            var uri=req.RequestUri!;
            string text=uri.AbsolutePath switch {
                "/search" when uri.Query=="?q=%E4%B9%A6%20%2B&p=1" || uri.Query=="?q=book&p=1" =>
                    """<ul class="results"><li><a href="/detail">书名：测试</a><span>略</span><span>作者<i>略</i></span></li></ul>""",
                "/detail"=>"<a id=toc href='list/1'>目录</a>",
                "/list/1"=>"<div class=items><a href='../chapter/2'>第二章</a></div><a class=next href='2'>下页</a>",
                "/list/2"=>"<div class=items><a href='../chapter/1'>第一章</a></div>",
                "/chapter/1"=>"<div id=main><p>开头</p><p>中间尾注</p></div><a class=next href='1b'>下页</a>",
                "/chapter/1b"=>"<div id=main><p>结尾</p></div><a class=next href='1'>循环</a>",
                "/chapter/2"=>"<p>未匹配</p>",
                "/json"=>"""{"data":{"list":[{"names":["旧","新"],"uri":"/detail"}]}}""",
                _=>throw new Exception("unexpected request "+uri)
            };
            return new(HttpStatusCode.OK){Content=new StringContent(text)};
        }));
        var web=new Online(client);
        var hit=(await web.Search(source,"书 +",default)).Single();
        check(hit.Name=="测试" && hit.Author=="作者" && hit.Link=="https://fixture.invalid/detail","搜索编码、链式选择、正负下标、正则清理和相对链接");
        check((await web.Search(legacy,"book",default)).Single().Link==hit.Link,"旧版搜索执行");
        var book=await web.Details(hit,default);
        check(book.Chapters.Select(x=>x.Title).SequenceEqual(["第一章","第二章"]),"详情、目录分页和全局倒序");
        var chapter=await web.Load(source,book.Chapters[0],default);
        check(chapter.Paragraphs.SequenceEqual(["开头","中间","结尾"]),"候选回退、正文分页、去尾注和防循环");
        try{await web.Load(source,book.Chapters[1],default);throw new Exception("empty chapter");}
        catch(InvalidDataException){check(true,"正文匹配失败时拒绝写入");}
        try{await web.Search(disabled,"book",default);throw new Exception("disabled source");}
        catch(InvalidDataException){check(true,"停用书源禁止联网");}
        var api=SourcePackage.Inspect("""
        {"bookSourceName":"接口","bookSourceUrl":"https://fixture.invalid","searchUrl":"/json",
        "ruleSearch":"{\"bookList\":\"@json:$.data.list[*]\",\"name\":\"$.names[-1]\",\"bookUrl\":\"$['uri']\"}",
        "ruleToc":{"chapterList":"$.chapters"},"ruleContent":{"content":"$.text"}}
        """).Items.Single();
        var jsonHit=(await web.Search(api,"q",default)).Single();
        check(jsonHit.Name=="新" && jsonHit.Link==hit.Link,"字符串子规则和基础 JSONPath");
        using(var dom=new RulePage("<b>1</b><b>3</b><i>2</i><i>4</i>",null)) {
            check(string.Concat(dom.Items("tag.b%%tag.i").Select(n=>n.Field("text")))=="1234" &&
                dom.Root.Field("b@text%%i@text")=="1\n2\n3\n4","交替取列表和文本");
            check(dom.Root.Field("b.0@text&&i[-1]@text")=="1\n4","合并取值");
        }
        var oldFix=Source.Parse(legacy.Json.Replace("#main@text","$id.main@text|tag.p@text#尾注#")).Single();
        check(oldFix.Rule("ruleContent","content")=="id.main@text||tag.p@text##尾注##","旧版正文标志、候选和替换语法转换");
        check(!Source.Parse(example.Replace("#missing@text||id.main@html","@js:result")).Single().Runnable &&
            !Source.Parse(example.Replace("#missing@text||id.main@html","//p/text()")).Single().Runnable,"依赖独立脚本或 XPath 的正文仅保存");
        if(Environment.GetEnvironmentVariable("READBOX_ANDROID_SAMPLE") is string path) {
            var original=SourcePackage.Read(path);
            var exported=SourcePackage.Inspect(SourcePackage.Export(original.Items));
            check(original.Items.Length>0 && original.Errors.Length==0 &&
                original.Items.Select(s=>s.Json).SequenceEqual(exported.Items.Select(s=>s.Json)),
                $"原版样本导入和导出字段一致，共 {original.Items.Length} 条，仅保存 {original.Items.Count(s=>!s.Runnable)} 条");
        }
    }
}