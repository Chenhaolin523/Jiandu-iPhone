using System.Net;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ReadBox;

static class RegressionChecks
{
    public static async Task Run(string folder,Action<bool,string> check)
    {
        using var real=Transport.Client();
        check(real.DefaultRequestHeaders.UserAgent.ToString().Contains("ReadBox"),"默认网络请求声明应用身份");
        foreach(string name in new[]{"gbk","gb2312","meta"}) {
            using var response=new HttpResponseMessage(HttpStatusCode.OK) {
                Content=new ByteArrayContent(Encoding.GetEncoding(936).GetBytes("<meta charset=gbk>简体中文"))
            };
            response.Content.Headers.ContentType=new("text/html"){CharSet=name=="meta"?null:name};
            check((await Transport.Text(response,default)).EndsWith("简体中文"),"中文网页解码 "+name);
        }
        var source=Source.Parse("""
        {"bookSourceName":"测试","bookSourceUrl":"https://book.invalid","searchUrl":"/s",
         "ruleSearch":{"bookList":"a","name":"text","bookUrl":"href"},
         "ruleToc":{"chapterList":"a"},"ruleContent":{"content":"article"}}
        """).Single();
        using(var linkClient=new HttpClient(new Fake((request,ct)=>request.RequestUri!.AbsolutePath=="/list"?
            new(HttpStatusCode.Redirect){Headers={Location=new Uri("https://cdn.invalid/list.json")}}:
            new(HttpStatusCode.OK){Content=new StringContent("\uFEFF["+source.Json+"]")}))) {
            var incoming=await SourcePackage.Download(linkClient," https://book.invalid/list ",default);
            check(incoming.Items.Single().Runnable,"通过 HTTPS 链接和 CDN 导入 JSON");
        }
        using(var gbkLinkClient=new HttpClient(new Fake((request,ct)=>
            new(HttpStatusCode.OK){Content=new ByteArrayContent(Encoding.GetEncoding(54936).GetBytes("["+source.Json+"]"))}))) {
            var incoming=await SourcePackage.Download(gbkLinkClient,"https://book.invalid/gbk.json",default);
            check(incoming.Items.Single().Name=="测试","书源链接支持 GB18030 回退解码");
        }
        using(var blocked=new HttpClient(new Fake((request,ct)=>new(HttpStatusCode.Redirect){Headers={Location=new Uri("http://bad.invalid/")}}))) {
            try {await SourcePackage.Download(blocked,"https://book.invalid/list",default);throw new Exception("downgrade");}
            catch(InvalidDataException) {check(true,"书源链接拒绝降级重定向");}
        }
        var post=Source.Parse(source.Json.Replace("\"/s\"",JsonSerializer.Serialize(
            """/s,{"method":"POST","charset":"GBK","body":"key={{key}}&page={{page}}","webView":false,"headers":{}}"""))).Single();
        using(var formClient=new HttpClient(new Fake((request,ct)=>{
            check(request.Method==HttpMethod.Post && request.Content!.Headers.ContentType!.MediaType=="application/x-www-form-urlencoded" &&
                request.Content.ReadAsStringAsync(ct).GetAwaiter().GetResult()=="key=%D6%D0%CE%C4%26%3D&page=1",
                "表单 POST 按 GBK 编码，兼容无害 webView:false 参数");
            return new(HttpStatusCode.OK){Content=new StringContent("<a href='book'>书名</a>")};
        }))) check((await new Online(formClient).Search(post,"中文&=",default)).Single().Name=="书名","书源 POST 搜索结果解析");
        var webViewPost=Source.Parse(source.Json.Replace("\"/s\"",JsonSerializer.Serialize(
            """/s,{"method":"POST","body":"key={{key}}","webView":true}"""))).Single();
        try {await new Online(real).Search(webViewPost,"q",default);throw new Exception("webView accepted");}
        catch(InvalidDataException) {check(true,"继续拒绝启用 webView 的搜索参数");}
        foreach(string to in new[]{"https://www.book.invalid/path/results","https://different.invalid/test","http://book.invalid/s","/s"}) {
            int calls=0;
            using var redirects=new HttpClient(new Fake((request,ct)=>{
                calls++;
                if(request.RequestUri!.AbsolutePath=="/s")
                    return new(HttpStatusCode.MovedPermanently){Headers={Location=new Uri(to,UriKind.RelativeOrAbsolute)}};
                return new(HttpStatusCode.OK){Content=new StringContent("<a href='book'>读物</a>")};
            }));
            if(to.StartsWith("https://www.")) {
                var hit=(await new Online(redirects).Search(source,"q",default)).Single();
                check(hit.Link=="https://www.book.invalid/path/book" && calls==2,"www 重定向后使用最终页面地址解析相对链接");
            } else {
                try {await new Online(redirects).Search(source,"q",default); throw new Exception("unsafe redirect");}
                catch(InvalidDataException){check(calls==(to=="/s"?6:1),"拒绝跨域、降级或循环跳转 "+to);}
            }
        }
        foreach(bool weak in new[]{true,false}) {
            var remote=new Snapshot(1,[new Progress("book",new(0,2,100),[])]);
            using var noTag=new HttpClient(new Fake((req,ct)=>{
                if(req.Method!=HttpMethod.Get) throw new Exception("unsafe write");
                var r=new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(remote,ModelJson.Default.Snapshot))};
                if(weak) r.Headers.ETag=new("\"1\"",true);
                return r;
            }));
            var dav=new Dav(noTag);
            var merged=await dav.Sync(new(1,[]),"https://dav.invalid","a","b",default);
            check(dav.DownloadOnly && merged.Books.Single().At.Row==2,weak?"弱 ETag 只读合并":"无 ETag 只读合并");
        }
        var book=Import.Txt("b","测试","001 序言\n开头\n【第一章】\n正文\n002 后续\n结束");
        check(book.Chapters.Length==3 && book.Chapters[1].Title=="【第一章】","数字和括号标题分章");
        var wrapped=Import.Txt("outer","简体","【1 第1章】\n第1章 春天\n第一段\n【2 第2章】\n第二段\n第1章 春天\n【3 第3章】\n第三段");
        check(wrapped.Chapters.Length==3 && wrapped.Chapters[0].Paragraphs.Length==2 &&
            wrapped.Chapters[2].Title=="【3 第3章】","导出编号覆盖重复内层章名，保留正文");
        check(new[]{"第 １２ 章 逗号","卷二 山川","正文 第五回","Chapter IV","序言","001. 月亮","001 你好，世界","002 谁来了？","★第一章 启程","【第四章】","尾聲"}
            .All(Import.IsHeading) && !Import.IsHeading("一回头，他看到了小鸟") && !Import.IsHeading("3.14 米") &&
            !Import.IsHeading("10:30 出发") && !Import.IsHeading("三、五个人站在门口说着今天的事情"),
            "中英标题、符号标点、全角数字和正文误判");
        var gapped=Import.Txt("gap","缺号","【1 第1章】\n第一段\n【2 第2章】\n第二段\n【4 第4章】\n第四段");
        check(gapped.Chapters.Length==3 && gapped.Chapters[2].Title=="【4 第4章】","递增导出编号容忍偶发跳号");
        string[][] chapters=[["今天。明天！","第一句。第二句。"],["最后一章。"],[new string('甲',180)+"𠮷。"]];
        Task<Cursor?> JumpTo(Cursor from,Jump jump,bool forward)=>ReadingNavigation.Move(from,jump,forward,chapters.Length,
            i=>Task.FromResult(chapters[i]),[new(0,1,"上"),new(1,100,"坏"),new(2,0,"下")],2,default);
        check(await JumpTo(new(0,0),Jump.Sentence,true)==new Cursor(0,0,3) &&
            await JumpTo(new(0,0,3),Jump.Sentence,false)==new Cursor(0,0),"句子双向跳转");
        check(await JumpTo(new(1,0),Jump.Sentence,false)==new Cursor(0,1,4) &&
            await JumpTo(new(0,1,5),Jump.Sentence,true)==new Cursor(1,0),"句子跨章节跳转");
        check(await JumpTo(new(1,0),Jump.Paragraph,false)==new Cursor(0,1) &&
            await JumpTo(new(0,1),Jump.Paragraph,true)==new Cursor(1,0),"段落跨章节跳转");
        check(await JumpTo(new(0,1),Jump.Chapter,true)==new Cursor(1,0) &&
            await JumpTo(new(1,0),Jump.Chapter,false)==new Cursor(0,0),"上一章与下一章");
        check(await JumpTo(new(0,1),Jump.Bookmark,true)==new Cursor(2,0) &&
            await JumpTo(new(1,0),Jump.Bookmark,false)==new Cursor(0,1),"书签双向跳转和失效书签");
        check(await JumpTo(new(0,0),Jump.Chapter,false)==null &&
            await JumpTo(new(2,0),Jump.Paragraph,true)==null &&
            await JumpTo(new(0,0),Jump.Seconds15,false)==null,"书首书末边界");
        foreach(var unit in new[]{Jump.Seconds15,Jump.Seconds30,Jump.Seconds60}) {
            var target=await JumpTo(new(2,0),unit,true);
            check(target?.Offset==unit.Seconds()*2 && (await JumpTo(target.Value,unit,false))==new Cursor(2,0),
                $"按估算语速跳转 {unit.Seconds()} 秒及跨章快退");
        }
        check((await JumpTo(new(1,0),Jump.Seconds15,true))?.Chapter==2 &&
            (await JumpTo(new(2,0),Jump.Seconds15,false))?.Chapter<2,"按秒跨章跳转");
        foreach(bool modern in new[]{false,true}) {
            string file=Path.Combine(folder,modern?"three.epub":"two.epub");
            using(var zip=ZipFile.Open(file,ZipArchiveMode.Create)) {
                void Add(string key,string value) {
                    using var writer=new StreamWriter(zip.CreateEntry(key).Open());writer.Write(value);
                }
                Add("META-INF/container.xml","<container><rootfile full-path='OPS/main.opf'/></container>");
                string item=modern?"properties='nav' media-type='application/xhtml+xml'":"media-type='application/x-dtbncx+xml'";
                Add("OPS/main.opf",$"""
                <package><metadata><meta name="cover" content="img"/></metadata><manifest>
                <item id="toc" href="n/toc" {item}/><item id="img" href="cover.jpg" media-type="image/jpeg"/>
                <item id="c" href="text/c.xhtml" media-type="application/xhtml+xml"/>
                </manifest><spine><itemref idref="c"/></spine></package>
                """);
                Add("OPS/n/toc",modern?
                    "<html><nav><a href='../text/c.xhtml#top'>第一章</a></nav></html>":
                    "<ncx><navPoint><navLabel><text>第一章</text></navLabel><content src='../text/c.xhtml#top'/></navPoint></ncx>");
                Add("OPS/text/c.xhtml","<html><body><p>第一章</p><p>正文</p></body></html>");
                Add("OPS/cover.jpg","cover");
            }
            var epub=Import.Read(file);
            check(epub.Chapters.Single().Title=="第一章" && epub.Chapters[0].Paragraphs.Single()=="正文" &&
                epub.Cover?.Length==5,modern?"EPUB 3 nav 目录":"EPUB 2 NCX 目录和封面");
        }
        foreach(bool missingFirst in new[]{false,true}) {
            string malformed=Path.Combine(folder,missingFirst?"missing-first.epub":"duplicate.epub");
            File.Copy(Path.Combine(folder,"three.epub"),malformed);
            using(var zip=ZipFile.Open(malformed,ZipArchiveMode.Update)) {
                zip.GetEntry("OPS/main.opf")!.Delete();
                using(var writer=new StreamWriter(zip.CreateEntry("OPS/main.opf").Open()))
                    writer.Write($"""
                        <package><manifest>
                        <item id="c" href="{(missingFirst?"absent.xhtml":"text/c.xhtml")}" media-type="application/xhtml+xml"/>
                        <item id="c" href="second.xhtml" media-type="application/xhtml+xml"/>
                        </manifest><spine><itemref idref="c"/></spine></package>
                        """);
                using var other=new StreamWriter(zip.CreateEntry("OPS/second.xhtml").Open());
                other.Write("<body><p>备用内容</p></body>");
            }
            var chapter=Import.Read(malformed).Chapters.Single();
            check(chapter.Paragraphs.Last()==(missingFirst?"备用内容":"正文"),
                missingFirst?"EPUB 重复 ID 跳过不存在的首个资源":"EPUB 重复 ID 优先保留首个有效资源");
        }
        foreach(bool modern in new[]{true,false}) {
            var file=Path.Combine(folder,modern?"three.epub":"two.epub");
            using(var zip=ZipFile.Open(file,ZipArchiveMode.Update)) {
                void Replace(string key,string body) {
                    zip.GetEntry(key)!.Delete();
                    using var writer=new StreamWriter(zip.CreateEntry(key).Open());writer.Write(body);
                }
                Replace("OPS/n/toc",modern?
                    "<html><meta charset=utf-8><nav><a href='../text/c.xhtml#one'>春</a><a href='../text/c.xhtml#two'>夏</a></nav></html>":
                    "<ncx><navPoint><navLabel><text>春</text></navLabel><content src='../text/c.xhtml#one'/></navPoint><navPoint><navLabel><text>夏</text></navLabel><content src='../text/c.xhtml#two'/></navPoint></ncx>");
                Replace("OPS/text/c.xhtml","<body><div id='one'>甲</div><a name='two'></a><p>乙</p></body>");
            }
            var contents=Import.Read(file);
            check(contents.Chapters.Select(c=>c.Title).SequenceEqual(["春","夏"]) &&
                contents.Chapters.SelectMany(c=>c.Paragraphs).SequenceEqual(["甲","乙"]),
                modern?"EPUB 3 HTML5 nav 目录与同一文件多锚点":"EPUB 2 同一文件多锚点");
        }
        string pEpub=Path.Combine(folder,"pheadings.epub");
        using(var zip=ZipFile.Open(pEpub,ZipArchiveMode.Create)) {
            void Add(string key,string value) {
                using var writer=new StreamWriter(zip.CreateEntry(key).Open());writer.Write(value);
            }
            Add("META-INF/container.xml","<container><rootfile full-path='content.opf'/></container>");
            Add("content.opf","""
                <package><metadata><dc:title xmlns:dc="http://purl.org/dc/elements/1.1/">合集</dc:title>
                <dc:description xmlns:dc="http://purl.org/dc/elements/1.1/">一本测试简介</dc:description></metadata>
                <manifest><item id="b" href="book.xhtml" media-type="application/xhtml+xml"/></manifest>
                <spine><itemref idref="b"/></spine></package>
                """);
            Add("book.xhtml","<body><p>第一章 启程</p><p>内容甲</p><p>第二章 归来</p><p>内容乙</p></body>");
        }
        var pBook=Import.Read(pEpub);
        check(pBook.Chapters.Select(c=>c.Title).SequenceEqual(["第一章 启程","第二章 归来"]) &&
            pBook.Intro=="一本测试简介","EPUB 无锚点多章 <p> 标题拆分与简介提取");
        var introSrc=Source.Parse("""
            {"bookSourceName":"简介源","bookSourceUrl":"https://intro.invalid","searchUrl":"/s?q={{key}}",
             "ruleSearch":{"bookList":"li","name":"a@text","author":".au@text","bookUrl":"a@href","intro":".desc@text"},
             "ruleBookInfo":{"intro":"#summary@text"},
             "ruleToc":{"chapterList":".ch a","chapterName":"text","chapterUrl":"href"},
             "ruleContent":{"content":"#body@text"}}
            """).Single();
        using(var introClient=new HttpClient(new Fake((req,ct)=>{
            string html=req.RequestUri!.AbsolutePath switch {
                "/s"=>"<ul><li><a href='/b1'>山海录</a><span class=au>张三</span><span class=desc>搜索简介</span></li><li><a href='/b2'>星辰传</a><span class=au>李四</span></li></ul>",
                "/b1"=>"<div id=summary>详情页完整简介</div><div class=ch><a href='/c1'>第一章</a></div>",
                _=>"<div class=ch><a href='/c1'>第一章</a></div>"
            };
            return new(HttpStatusCode.OK){Content=new StringContent(html)};
        }))) {
            var web=new Online(introClient);
            var hits=await web.Search(introSrc,"山海",default);
            check(hits.Length==2 && hits[0].Intro=="搜索简介" && hits[1].Intro=="" &&
                hits.Count(h=>h.Matches("山海",SearchScope.Title))==1 &&
                hits.Count(h=>h.Matches("李四",SearchScope.Author))==1 &&
                hits.Count(h=>h.Matches("山海",SearchScope.All))==2,"书源搜索简介、空简介回退与搜索范围筛选");
            var full=await web.Details(hits[0],default);
            check(full.Intro=="详情页完整简介" && full.Chapters.Length==1,"详情页简介提取与目录加载");
        }
        string path=Path.Combine(folder,"storage.db");
        using var library=new Library(path);
        library.Save(new Book("local","old","Q",[new("合并",["甲","乙","丙"])]));
        library.Move("local",0,2);library.Add("local",new(0,1,"乙"));library.Group("local","小说");library.Count("local",82);
        library.ImportLocal(new Book("local","New Name","作者",[new("一",["甲"]),new("二",["乙","丙"])]));
        var saved=library.Shelf().Single();
        check(saved.At is {Chapter:1,Row:1} && saved.Group=="小说" && saved.Seconds==82 &&
            library.Marks("local").Single() is {Chapter:1,Row:0},"重导同一本书，进度、书签、分组和时长");
        check(saved.Matches("new") && saved.Matches("作者") && !saved.Matches("e作"),"仅按书名或作者匹配");
        library.Save(book);
        using var second=new Library(path);
        var index=second.Open("b",false);
        check(index.Chapters.All(c=>c.Paragraphs.Length==0) && second.ReadChapter("b",1,"")!.Single()=="正文","独立连接按需读取正文");
        using var sql=new SqliteConnection($"Data Source={path};Pooling=False");sql.Open();
        using var cmd=sql.CreateCommand();
        cmd.CommandText="PRAGMA journal_mode";
        check((string?)cmd.ExecuteScalar()=="wal","SQLite 文件库启用 WAL");
        cmd.CommandText="UPDATE books SET body=@data WHERE id='b'; DELETE FROM chapter_text WHERE id='b'";
        cmd.Parameters.AddWithValue("@data",JsonSerializer.SerializeToUtf8Bytes(book,ModelJson.Default.Book));
        cmd.ExecuteNonQuery();
        check(second.Open("b",false).Chapters[1].Paragraphs.Single()=="正文","升级前整书格式仍可打开");
        var online=new Book("test","在线","",[new("一",[],"https://book.invalid/c")],"https://book.invalid");
        library.Save(online);
        library.SaveChapter("test",0,online.Chapters[0] with {Paragraphs=["缓存"]});
        library.Save(online);
        check(second.Open("test").Chapters[0].Paragraphs.Single()=="缓存" &&
            second.ReadChapter("test",0,"https://book.invalid/other")==null,"目录更新保留匹配网址的章节缓存");
        second.Delete("test");
        check(library.ReadChapter("test",0,online.Chapters[0].Url)==null,"移除书籍清除章节缓存");
    }
}