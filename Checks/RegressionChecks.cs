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
        var playbackBook=new Book("playback","测试","",[
            new("第一章",chapters[0],"chapter-a"),new("第二章",chapters[1],"chapter-b"),new("第三章",chapters[2],"chapter-c")
        ]);
        var readerBook=playbackBook with { Chapters=playbackBook.Chapters.Select(c=>c with {Paragraphs=[]}).ToArray() };
        var origin=new Cursor(0,0);
        var paused=new Cursor(1,0,3);
        var pageRows=Enumerable.Range(0,13).Select(i=>(Top:120d+i*52,Bottom:172d+i*52)).ToArray();
        check(ReadingNavigation.PageAnchor(pageRows,660,618,true)==9,"标准字号前翻停在屏幕内完整段落的开头，并保留重叠行");
        check(ReadingNavigation.PageAnchor(pageRows,660,618,false)==0,"后翻根据可见段落底部定位，不依赖之前章节的估算高度");
        check(ReadingNavigation.PageAnchor([(-180,950)],660,618,true)==-1 &&
            ReadingNavigation.PageAnchor([(-180,950)],660,618,false)==-1,"超高段落内仍可按屏前后翻动");
        check(ReadingNavigation.AudioCursor(readerBook,playbackBook,paused,true,origin)==paused,
            "后台跨章后耳机暂停，优先采用播放器的首段与句内位置");
        check(ReadingNavigation.AudioCursor(readerBook,playbackBook,paused,false,new(1,0))==paused,
            "音频会话已释放但保存的段落一致时保留句内位置");
        check(ReadingNavigation.AudioCursor(readerBook,playbackBook,paused,false,origin)==null &&
            ReadingNavigation.AudioCursor(readerBook,playbackBook,new(0,1,2),false,origin)==null,
            "停止后的旧播放器位置不能覆盖新选章节或段落");
        check(ReadingNavigation.AudioCursor(readerBook,playbackBook with {Id="other"},paused,true,origin)==null &&
            ReadingNavigation.AudioCursor(readerBook,playbackBook with {Chapters=[new("变更",["甲"],"different")]},origin,true,origin)==null &&
            ReadingNavigation.AudioCursor(readerBook,playbackBook,new(0,80),true,origin)==null,
            "拒绝其他图书、目录已变或越界的旧朗读位置");
        check(ReadingNavigation.AudioCursor(readerBook,playbackBook,new(2,0,181),true,origin)==new Cursor(2,0,180),
            "句内恢复不截断扩展汉字");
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
        var trackedOnline=new Book("hist-1","远山来信","作者甲",[new("第一章",["甲"],"https://book.invalid/1"),new("第二章",["乙"],"https://book.invalid/2")],"https://book.invalid","https://book.invalid/book1",Intro:"简介");
        library.Save(trackedOnline);
        const long openedAt=1767000000000L;
        string legacyPath=Path.Combine(folder,"pre-opened.db");
        using(var old=new Library(legacyPath)) {
            old.Save(book);
            old.Move(book.Id,1,0);
            old.RecordHistory(trackedOnline,0,0);
        }
        using(var connection=new SqliteConnection($"Data Source={legacyPath};Pooling=False")) {
            connection.Open();
            using var command=connection.CreateCommand();
            command.CommandText="""
                ALTER TABLE books DROP COLUMN opened;
                ALTER TABLE history DROP COLUMN opened;
                UPDATE books SET modified=1000;
                UPDATE history SET modified=2000;
                """;
            command.ExecuteNonQuery();
        }
        using(var upgraded=new Library(legacyPath)) {
            check(upgraded.Shelf().Single().LastOpened==1000 && upgraded.History().Single().LastOpened==2000,
                "旧库升级保留在架和已移除书籍的历史时间");
            upgraded.Apply(new Snapshot(1,[new(book.Id,new(0,1,5000),[])]));
            upgraded.Move(trackedOnline.Id,1,0);
        }
        using(var reopened=new Library(legacyPath)) {
            check(reopened.Shelf().Single() is {LastOpened:1000,At.Modified:5000} &&
                reopened.History().Single().LastOpened==2000,"同步、后台更新及重启不会改写旧版最后打开时间");
        }
        using(var preview=new Library(":memory:")) {
            preview.MarkOpened(trackedOnline.Id,openedAt);
            check(preview.History().Count==0,"仅打开试读页不创建可恢复的记录");
            preview.RecordHistory(trackedOnline,0,0,openedAt);
            var oldItem=preview.History().Single();
            preview.RecordHistory(trackedOnline,1,0);
            preview.Count(trackedOnline.Id,21);
            preview.RestoreHistory(trackedOnline,oldItem);
            check(preview.Shelf().Single() is {LastOpened:openedAt,Seconds:21,At.Chapter:1},
                "恢复时采用最新进度和时长，保留试读最初的打开时间");
            preview.MarkOpened(trackedOnline.Id,openedAt-100);
            preview.RecordHistory(trackedOnline,1,0);
            check(preview.Shelf().Single().LastOpened==openedAt-100 &&
                preview.History().Single().LastOpened==openedAt-100,"系统时间回调后以实际再次打开的时间为准");
        }
        library.MarkOpened(trackedOnline.Id,openedAt);
        library.RecordHistory(trackedOnline,1,0);
        library.Count(trackedOnline.Id,45);
        library.RecordHistory(book,0,0); // local book should not be stored in online restore history
        library.Delete(trackedOnline.Id);
        var history=library.History();
        check(history.Count==1 && history[0].Id=="hist-1" && history[0].At.Chapter==1 && history[0].Seconds==45 &&
            history[0].LastOpened==openedAt &&
            history[0].Source=="https://book.invalid" && history[0].Url=="https://book.invalid/book1",
            "在线书籍播放或滚动后写入阅读历史，从书架移除后仍保留并可恢复");
        library.RestoreHistory(trackedOnline,history.Single());
        var restored=library.Shelf().Single(x=>x.Id==trackedOnline.Id);
        check(restored.At.Chapter==1 && restored.Seconds==45 && library.History().Single().Seconds==45 &&
            restored.LastOpened==openedAt && restored.At.Modified==history.Single().At.Modified,
            "恢复在线书籍后时长不重复累加且保留最后一次打开时间");
        library.Count(trackedOnline.Id,12);
        library.Delete(trackedOnline.Id);
        check(library.History().Single().Seconds==57,"重复移除后只增加实际阅读时间");
        library.DeleteHistory("hist-1");
        check(library.History().Count==0,"阅读历史支持删除单条记录");

        // Multi-format ebook import checks: MOBI (uncompressed, PalmDOC LZ77, DRM rejection), FB2, DOCX, HTML, Markdown, RTF
        static byte[] BuildMobi(string html,ushort compression,ushort encryption,string title,string author,string intro) {
            byte[] textBytes=Encoding.UTF8.GetBytes(html);
            byte[] payload;
            if(compression==2) {
                using var ms=new MemoryStream();
                // Simple valid PalmDOC stream: literal run chunks (0x01..0x08) + space-compressed ASCII + back-ref test
                int i=0;
                while(i<textBytes.Length) {
                    if(textBytes[i]==(byte)' ' && i+1<textBytes.Length && textBytes[i+1]>=0x40 && textBytes[i+1]<=0x7F) {
                        ms.WriteByte((byte)(textBytes[i+1]^0x80));
                        i+=2;
                    } else if(textBytes[i]==0 || (textBytes[i]>=0x09 && textBytes[i]<=0x7F)) {
                        ms.WriteByte(textBytes[i++]);
                    } else {
                        int n=Math.Min(8,textBytes.Length-i);
                        ms.WriteByte((byte)n);
                        ms.Write(textBytes,i,n);
                        i+=n;
                    }
                }
                payload=ms.ToArray();
            } else payload=textBytes;

            using var exth=new MemoryStream();
            void WriteExth(uint type,string val) {
                var b=Encoding.UTF8.GetBytes(val);
                Span<byte> hdr=stackalloc byte[8];
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(hdr[..4],type);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(hdr[4..8],(uint)(8+b.Length));
                exth.Write(hdr); exth.Write(b);
            }
            WriteExth(100,author);
            WriteExth(103,intro);
            WriteExth(503,title);
            byte[] exthBody=exth.ToArray();
            byte[] exthAll=new byte[12+exthBody.Length];
            Encoding.ASCII.GetBytes("EXTH",exthAll.AsSpan(0,4));
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(exthAll.AsSpan(4,4),(uint)exthAll.Length);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(exthAll.AsSpan(8,4),3);
            exthBody.CopyTo(exthAll,12);

            int mobiHeaderLen=232;
            byte[] rec0=new byte[16+mobiHeaderLen+exthAll.Length];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(rec0.AsSpan(0,2),compression);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(rec0.AsSpan(4,4),(uint)textBytes.Length);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(rec0.AsSpan(8,2),1);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(rec0.AsSpan(10,2),4096);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(rec0.AsSpan(12,2),encryption);
            Encoding.ASCII.GetBytes("MOBI",rec0.AsSpan(16,4));
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(rec0.AsSpan(20,4),(uint)mobiHeaderLen);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(rec0.AsSpan(28,4),65001);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(rec0.AsSpan(128,4),0x40);
            exthAll.CopyTo(rec0,16+mobiHeaderLen);

            int headerSize=78+2*8;
            byte[] pdb=new byte[headerSize+rec0.Length+payload.Length];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(pdb.AsSpan(76,2),2);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(pdb.AsSpan(78,4),(uint)headerSize);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(pdb.AsSpan(86,4),(uint)(headerSize+rec0.Length));
            rec0.CopyTo(pdb,headerSize);
            payload.CopyTo(pdb,headerSize+rec0.Length);
            return pdb;
        }
        string mobiFile=Path.Combine(folder,"test.mobi");
        File.WriteAllBytes(mobiFile,BuildMobi("<html><body><h1>第一章 风起</h1><p>第一段内容。</p><h1>第二章 云涌</h1><p>Hello world 第二段。</p></body></html>",2,0,"风起云涌","林渊","一部武侠小说"));
        var mobiBook=Import.Read(mobiFile);
        check(mobiBook.Title=="风起云涌" && mobiBook.Author=="林渊" && mobiBook.Intro=="一部武侠小说" &&
            mobiBook.Chapters.Length==2 && mobiBook.Chapters[1].Paragraphs[0]=="Hello world 第二段。","MOBI PalmDOC 解压、EXTH 元数据与分章");

        string drmMobi=Path.Combine(folder,"drm.azw3");
        File.WriteAllBytes(drmMobi,BuildMobi("<p>secret</p>",2,2,"加密书","作者",""));
        try { Import.Read(drmMobi); throw new Exception("DRM accepted"); }
        catch(InvalidDataException ex) { check(ex.Message.Contains("DRM"),"拒绝带 DRM 加密的 AZW3/MOBI"); }

        string fb2File=Path.Combine(folder,"novel.fb2");
        File.WriteAllText(fb2File,"""
            <?xml version="1.0" encoding="utf-8"?>
            <FictionBook>
              <description><title-info>
                <author><first-name>张</first-name><last-name>三</last-name></author>
                <book-title>星海漫游</book-title>
                <annotation><p>远航故事。</p></annotation>
              </title-info></description>
              <body>
                <section><title><p>第一章 启航</p></title><p>飞船升空。</p></section>
                <section><title><p>第二章 登陆</p></title><p>踏上新星。</p></section>
              </body>
            </FictionBook>
            """,Encoding.UTF8);
        var fb2Book=Import.Read(fb2File);
        check(fb2Book.Title=="星海漫游" && fb2Book.Author=="张 三" && fb2Book.Intro=="远航故事。" &&
            fb2Book.Chapters.Length==2 && fb2Book.Chapters[1].Title=="第二章 登陆","FB2 电子书解析与元数据");

        File.WriteAllText(fb2File,"<FictionBook><body><p>前</p><section><p>中</p></section><p>后</p></body></FictionBook>");
        check(Import.Read(fb2File).Chapters.SelectMany(c=>c.Paragraphs).SequenceEqual(["前","中","后"]),
            "FB2 保留章节前后的独立段落");
        File.WriteAllText(fb2File,"<FictionBook><body>"+string.Concat(Enumerable.Repeat("<section>",130))+"<p>内容</p>"+
            string.Concat(Enumerable.Repeat("</section>",130))+"</body></FictionBook>");
        try {Import.Read(fb2File);throw new Exception("FB2 depth");}
        catch(InvalidDataException){check(true,"FB2 拒绝过深的嵌套");}

        string docxFile=Path.Combine(folder,"doc.docx");
        using(var zip=ZipFile.Open(docxFile,ZipArchiveMode.Create)) {
            void Add(string k,string v) { using var w=new StreamWriter(zip.CreateEntry(k).Open()); w.Write(v); }
            Add("docProps/core.xml","""<cp:coreProperties xmlns:cp="http://schemas.openxmlformats.org/package/2006/metadata/core-properties" xmlns:dc="http://purl.org/dc/elements/1.1/"><dc:title>文档书</dc:title><dc:creator>王五</dc:creator></cp:coreProperties>""");
            Add("word/document.xml","""
                <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body>
                  <w:p><w:pPr><w:pStyle w:val="Heading1"/></w:pPr><w:r><w:t>第一章 晨光</w:t></w:r></w:p>
                  <w:p><w:r><w:t>正文第一段。</w:t></w:r></w:p>
                  <w:p><w:pPr><w:pStyle w:val="Heading1"/></w:pPr><w:r><w:t>第二章 暮色</w:t></w:r></w:p>
                  <w:p><w:r><w:t>正文第二段。</w:t></w:r></w:p>
                </w:body></w:document>
                """);
        }
        var docxBook=Import.Read(docxFile);
        check(docxBook.Title=="文档书" && docxBook.Author=="王五" && docxBook.Chapters.Length==2 &&
            docxBook.Chapters[1].Paragraphs[0]=="正文第二段。","DOCX 文档分章与正文提取");

        string htmlFile=Path.Combine(folder,"story.html");
        File.WriteAllText(htmlFile,"<html><head><title>网页小说</title></head><body><h2>第一章 初遇</h2><p>雨落下来。</p><h2>第二章 告别</h2><p>风停了。</p></body></html>",Encoding.UTF8);
        var htmlBook=Import.Read(htmlFile);
        check(htmlBook.Title=="网页小说" && htmlBook.Chapters.Length==2 && htmlBook.Chapters[0].Title=="第一章 初遇","HTML 电子书分章解析");

        string mdFile=Path.Combine(folder,"notes.md");
        File.WriteAllText(mdFile,"# 编程随笔\n\n## 第一章 开始\n\n这是**加粗**和[链接文字](https://example.com)的段落。\n\n## 第二章 深入\n\n> 引用段落。\n",Encoding.UTF8);
        var mdBook=Import.Read(mdFile);
        check(mdBook.Title=="编程随笔" && mdBook.Chapters.Length==2 &&
            mdBook.Chapters[0].Paragraphs[0]=="这是加粗和链接文字的段落。" &&
            mdBook.Chapters[1].Paragraphs[0]=="引用段落。","Markdown 分章与内联标记清理");

        string rtfFile=Path.Combine(folder,"letter.rtf");
        File.WriteAllText(rtfFile,@"{\rtf1\ansi\ansicpg936{\fonttbl{\f0 SimSun;}}{\info{\title IgnoreMe}}\uc1\u31532?\u19968?\u31456? \u24320?\u22987?\par \u27491?\u25991?\u20869?\u23481?\u12290?\par}",Encoding.ASCII);
        var rtfBook=Import.Read(rtfFile);
        check(rtfBook.Chapters.Length==1 && rtfBook.Chapters[0].Title=="第一章 开始" &&
            rtfBook.Chapters[0].Paragraphs[0]=="正文内容。","RTF Unicode 转义解析与头信息过滤");

        File.WriteAllText(rtfFile,new string('{',600)+"very deep"+new string('}',600));
        try {Import.Read(rtfFile);throw new Exception("RTF depth");}
        catch(InvalidDataException){check(true,"RTF 拒绝过深的嵌套");}

        check(Import.IsSupported("book.pdf") && Import.IsSupported("book.azw3") && !Import.IsSupported("photo.png"),"支持格式扩展名检查");
        check(Online.SearchError(source,"测试")==null && Online.SearchError(webViewPost,"测试")!=null,"多书源并发搜索前置语法预检");
        check(ReadingNavigation.SentenceAt("第一句。“第二句！”第三句。",0)=="第一句。" &&
            ReadingNavigation.SentenceAt("第一句。“第二句！”第三句。",6)=="“第二句！”" &&
            ReadingNavigation.SentenceAt("第一句。“第二句！”第三句。",12)=="第三句。","按偏移提取当前完整句子用于暂停朗读反馈");
        var searchBook=new Book("search-demo","测试小说","作者",[
            new("第一章 风起",["天边乌云密布。陈伶披着大红戏袍走过雨夜。","远处传来雷声。"]),
            new("第二章 云涌",[])
        ]);
        var exactHit=ReadingNavigation.SearchBook(searchBook,"大红戏袍",c=>c==1?["陈伶在戏台前停下脚步，转身望向灰界。"]:null);
        check(exactHit.Matches.Length==1 && exactHit.SearchedChapters==2 &&
            exactHit.Matches[0].Sentence=="陈伶披着大红戏袍走过雨夜。" && exactHit.Matches[0].ChapterTitle=="第一章 风起",
            "全文搜索精确匹配并提取整句与章节标题");
        var fuzzyHit=ReadingNavigation.SearchBook(searchBook,"陈伶戏台",c=>c==1?["陈伶在戏台前停下脚步，转身望向灰界。"]:null);
        check(fuzzyHit.Matches.Length==1 && fuzzyHit.Matches[0].Chapter==1 &&
            fuzzyHit.Matches[0].Sentence=="陈伶在戏台前停下脚步，转身望向灰界。",
            "全文搜索支持模糊顺序匹配并跨未加载章节读取");
        var multiTokenHit=ReadingNavigation.SearchBook(searchBook,"雨夜 戏袍",c=>c==1?["陈伶在戏台前停下脚步，转身望向灰界。"]:null);
        check(multiTokenHit.Matches.Length==1 && multiTokenHit.Matches[0].Chapter==0,
            "全文搜索支持空格多关键词匹配");
        check(PausedAudio.ForegroundTimeout(false,false,1000,31_000)==null &&
            PausedAudio.ForegroundTimeout(false,false,1000,7_201_000)==null &&
            PausedAudio.ForegroundTimeout(true,true,1000,7_201_000)==null,
            "锁屏、后台和通话中不安排闲置停播，暂停两小时也保留恢复机会");
        check(PausedAudio.ForegroundTimeout(true,false,1000,601_000)==TimeSpan.FromMinutes(20) &&
            PausedAudio.ForegroundTimeout(true,false,1000,1_801_000)==TimeSpan.Zero,
            "前台按暂停累计时长计算剩余时间，满三十分钟释放");
        var longSearch=new Book("long-search","多章节","作者",[
            new("首章",Enumerable.Repeat("灯火。海边的灯火。",320).ToArray()),new("末章",[])
        ]);
        var allHits=ReadingNavigation.SearchBook(longSearch,"灯火",_=>["最后的灯火。"]);
        check(allHits.Matches.Length==641 && allHits.Matches[1].Offset==6 && allHits.Matches[^1].Chapter==1 &&
            allHits.SearchedChapters==2,"不截断前 200 条，逐句返回同段命中并检索末章缓存");
        check(ReadingNavigation.SearchBook(longSearch,"火海").Matches.Length==0 &&
            ReadingNavigation.SearchBook(longSearch,"灯火 海边").Matches.Length==320,"多词及模糊检索不会跨句拼出结果");
        check(ReadingNavigation.SentenceRange("第一句。“第二句！”第三句。",6)==(4,10) && ReadingNavigation.SentenceRange("",3)==(0,0),
            "朗读高亮取得当前整句的范围");
        ImportShapes(folder,check);
        ShelfOrder(check);
        JumpHistory(check);
        await Downloads(check);
        await Updates(check);
        using(var cancelled=new CancellationTokenSource()) {
            cancelled.Cancel();
            bool stopped=false;
            try { ReadingNavigation.SearchBook(longSearch,"灯火",ct:cancelled.Token); }
            catch(OperationCanceledException) { stopped=true; }
            check(stopped,"关闭全文搜索可以取消扫描");
        }
        var okSource=Source.Parse("""
            {"bookSourceName":"正常源","bookSourceUrl":"https://ok.invalid","searchUrl":"/s?q={{key}}",
             "ruleSearch":{"bookList":"a","name":"text","bookUrl":"href"},
             "ruleToc":{"chapterList":"a"},"ruleContent":{"content":"article"}}
            """).Single();
        var deadSource=Source.Parse("""
            {"bookSourceName":"失效源","bookSourceUrl":"https://dead.invalid","searchUrl":"/s?q={{key}}",
             "ruleSearch":{"bookList":"a","name":"text","bookUrl":"href"},
             "ruleToc":{"chapterList":"a"},"ruleContent":{"content":"article"}}
            """).Single();
        var httpSource=Source.Parse("""
            {"bookSourceName":"明文源","bookSourceUrl":"http://plain.invalid","searchUrl":"/s?q={{key}}",
             "ruleToc":{"chapterList":"a"},"ruleContent":{"content":"article"}}
            """).Single();
        var pausedSource=okSource.Toggle();
        using(var checkClient=new HttpClient(new Fake((req,ct)=>req.RequestUri!.Host=="ok.invalid"
            ? new(HttpStatusCode.OK){Content=new StringContent("<html>首页</html>")}
            : new(HttpStatusCode.NotFound)))) {
            var checkedAll=await new Online(checkClient).CheckAll([okSource,deadSource,httpSource,pausedSource],default);
            check(checkedAll.Select(x=>x.Status).SequenceEqual([SourceStatus.Reachable,SourceStatus.Invalid,
                SourceStatus.Review,SourceStatus.Disabled]),"批量检测区分入口可访问、无效、待复查、停用");
            library.SaveSources([okSource,deadSource,httpSource]);
            library.SaveSources([deadSource.Toggle()]);
            check(library.RemoveInvalidSources(checkedAll)==0,"检测后被修改或停用的书源必须保留");
            library.SaveSources([deadSource]);
            check(library.RemoveInvalidSources(checkedAll)==1 && library.Sources().Count==2,
                "只批量清理无效且仍与检查结果一致的书源");
            library.SaveSources([pausedSource]);
            check(library.RemoveCheckedSources(checkedAll.Take(3))==1 && library.Sources().Single().Json==pausedSource.Json,
                "明细页批量删除跳过检查后被替换或停用的书源");
            library.SaveSources([okSource,httpSource]);
        }
        foreach(var code in new[]{HttpStatusCode.Forbidden,HttpStatusCode.TooManyRequests,HttpStatusCode.BadGateway}) {
            using var transient=new HttpClient(new Fake((req,ct)=>new(code)));
            var results=await new Online(transient).CheckAll([okSource],default);
            check(results.Single().Status==SourceStatus.Review,$"HTTP {(int)code} 留待复查");
        }
        using(var unavailable=new HttpClient(new Fake((req,ct)=>throw new HttpRequestException()))) {
            check((await new Online(unavailable).CheckAll([okSource],default)).Single().Status==SourceStatus.Review,
                "网络不通不能清理书源");
        }
        foreach(bool homepage in new[]{true,false}) {
            using var mixed=new HttpClient(new Fake((req,ct)=>(req.RequestUri!.AbsolutePath=="/")==homepage
                ?new(HttpStatusCode.OK){Content=new StringContent("有内容")}:new(HttpStatusCode.NotFound)));
            var result=(await new Online(mixed).CheckAll([okSource],default)).Single();
            check(result.Status==(homepage?SourceStatus.Review:SourceStatus.Reachable),"首页和搜索入口仅一个返回 404 时保留书源");
        }
        using(var cancel=new CancellationTokenSource()) {
            cancel.Cancel();
            try {await new Online(real).CheckAll([okSource],cancel.Token); throw new Exception("Expected cancellation");}
            catch(OperationCanceledException) {check(true,"取消检测不返回不完整的清理名单");}
        }
    }

    static void ImportShapes(string folder,Action<bool,string> check)
    {
        check(new[]{"第三回合开始了","第二部分内容比较复杂","第一回见到他，我就知道","Part 3 was harder","5 部手机","第三节课下课后"}
            .All(x=>!Import.IsNamedHeading(x)) &&
            new[]{"第一章时光倒流","第三部分：总结","12章启程","Part 3 The Return","chapter 1 the start"}.All(Import.IsNamedHeading),
            "正文句子不当作标题，无分隔的真实标题仍可识别");
        var prose=Import.Txt("p","正文数字","第一章 开始\n他说。\n3 个苹果放在桌上\n他数了数。\n2024 年春天的一个早晨\n下雨了。\n1998\n那一年。\n第二章 继续\n完。");
        check(prose.Chapters.Select(c=>c.Title).SequenceEqual(["第一章 开始","第二章 继续"]),"年份、数量和单独数字留在正文");
        var lists=Import.Txt("l","清单","第一章 做饭\n1. 准备工具\n2. 打开火\n3. 下锅\n吃饭。\n第二章 洗碗\n1. 放水\n2. 擦干\n好了。");
        check(lists.Chapters.Length==2 && lists.Chapters[0].Paragraphs.Length==4,"章内编号清单不拆章");
        var plain=Import.Txt("n","纯数字",string.Concat(Enumerable.Range(1,29).Concat(Enumerable.Range(60,30)).Select(i=>$"{i} 标题{i}\n正文{i}。\n"))+"2024 年那天\n完。");
        check(plain.Chapters.Length==59 && plain.Chapters[29].Title=="60 标题60","纯数字章名容忍缺章和混入的年份");

        string html=Path.Combine(folder,"wrapped.html");
        File.WriteAllText(html,"<html><body><h1>第一章\n  海图</h1><p>It was the best of times, it was the\nworst of times.\nIt was the age.</p>\n<p>他把信封翻过来，背面画了一张\n  海图。</p><pre>一行\n二行</pre><h1>第二章</h1><p>完。</p></body></html>");
        var wrapped=Import.Read(html);
        check(wrapped.Chapters[0].Title=="第一章海图" && wrapped.Chapters[0].Paragraphs.SequenceEqual([
            "It was the best of times, it was the worst of times. It was the age.","他把信封翻过来，背面画了一张海图。","一行","二行"]),
            "HTML 源码换行不拆段，预排版文字保留分行");
        using(var page=new RulePage("<div id=c>第一段。\n第二段还没\n说完。</div>",null))
            check(page.Root.Field("#c@text",true)=="第一段。\n第二段还没说完。","在线正文只在句末换行处分段");
        string md=Path.Combine(folder,"wrapped.md");
        File.WriteAllText(md,"# 笔记\n\nOne line\nthen another.\n\n1. 第一项\n2. 第二项\n\n中文写在\n两行。\n下一段。\n");
        check(Import.Read(md).Chapters.Single().Paragraphs.SequenceEqual(["One line then another.","1. 第一项","2. 第二项","中文写在两行。","下一段。"]),
            "Markdown 软换行合并，清单逐项保留");
        check(Import.JoinPages([
            "第一章 海风\n海边的小邮局每天只开两个小时，邮递员总是在天亮以前就到了门\n口，把灯点上。\n一阵海风把门吹开，门上的铜铃响了两声，他抬起头看见一位老人慢慢\n12",
            "走进来，手里拿着一叠旧明信片。\n老人笑了。\n- 13 -"])==
            "第一章 海风\n海边的小邮局每天只开两个小时，邮递员总是在天亮以前就到了门口，把灯点上。\n一阵海风把门吹开，门上的铜铃响了两声，他抬起头看见一位老人慢慢走进来，手里拿着一叠旧明信片。\n老人笑了。",
            "PDF 按版面断开的行和跨页句子重新合并，去掉页码");
        check(Import.JoinPages(["It was the best of times, it was the age of wis-\ndom, and it was the epoch of the long belief and\nof light."])==
            "It was the best of times, it was the age of wisdom, and it was the epoch of the long belief and of light.","PDF 英文断词合并");

        // The same file, imported again after its paragraphs were rebuilt.
        using var db=new Library(":memory:");
        db.Save(new Book("same","旧","",[new("正文",["甲甲甲甲。","他把信封翻过来，背面","画了一张海图。","乙乙乙乙。"])]));
        db.Apply(new Snapshot(1,[new Progress("same",new Position(0,2,100),[])]));
        db.Add("same",new(0,3,"乙"));
        db.ImportLocal(new Book("same","新","",[new("正文",["甲甲甲甲。","他把信封翻过来，背面画了一张海图。","乙乙乙乙。"])]));
        check(db.ShelfPosition("same") is {Chapter:0,Row:1} && db.Marks("same").Single().Row==2,"段落合并后进度和书签落在包含原文的段落");
        var remote=new Snapshot(1,[new Progress("same",new Position(0,2,200),[])]);
        check(db.ShelfPosition("same")?.Modified==100 && Dav.Merge(db.Export(),remote).Books.Single().At==remote.Books.Single().At,
            "重导只校准位置，不能用导入时间覆盖另一设备较新的阅读进度");
    }
    static void JumpHistory(Action<bool,string> check)
    {
        check(ReadingNavigation.ChapterLabel("第十二章 回信",12)==("第十二章","回信") && ReadingNavigation.ChapterLabel("第3章",0)==("第3章","") &&
            ReadingNavigation.ChapterLabel("第一章时光倒流",0)==("第一章","时光倒流") && ReadingNavigation.ChapterLabel("楔子",0)==("第 1 章","楔子") &&
            ReadingNavigation.ChapterLabel("第三回合开始了",4)==("第 5 章","第三回合开始了"),"跳转记录优先使用章节标题自带的编号");
        check(ReadingNavigation.Excerpt("第一句。第二句很长。",5)=="第二句很长。" && ReadingNavigation.Excerpt(new string('长',80),0).Length==61,"跳转记录取当前句并限制长度");
        using var db=new Library(":memory:");
        var book=new Book("j","跳转","",Enumerable.Range(1,40).Select(i=>new Chapter($"第{i}章",["甲句。乙句。","丙句。"])).ToArray());
        db.Save(book);
        db.AddJump("j",JumpKind.Search,new(0,0),"甲句。");
        db.AddJump("j",JumpKind.Search,new(0,0,3),"乙句。");
        check(db.Jumps("j").Select(j=>j.Offset).SequenceEqual([3,0]),"同段不同句的搜索跳转都可以返回");
        db.ClearJumps("j");
        db.AddJump("j",JumpKind.Left,new(0,1),"丙句。");
        db.AddJump("j",JumpKind.Left,new(1,1),"丙句。");
        check(db.Jumps("j").Single() is {Chapter:1,Kind:JumpKind.Left},"连续退出只保留最近一次上次阅读到");
        db.AddJump("j",JumpKind.Read,new(1,1),"丙句。");
        check(db.Jumps("j").Count==1,"出发位置已在记录中时不重复添加");
        db.AddJump("j",JumpKind.Read,new(2,0),"甲句。");
        db.AddJump("j",JumpKind.Search,new(5,0,3),"乙句。");
        db.AddJump("j",JumpKind.Contents,new(7,0),"");
        db.AddJump("j",JumpKind.Search,new(5,0,3),"乙句。");
        check(db.Jumps("j").Select(x=>(x.Kind,x.Chapter)).SequenceEqual([(JumpKind.Search,5),(JumpKind.Contents,7),(JumpKind.Read,2),(JumpKind.Left,1)]),
            "跳转记录从新到旧排列，重复跳转移到最前");
        check(db.Jumps("j")[0].Kind.Reason()=="通过搜索跳转" && db.Jumps("j")[3].Kind.Reason()=="上次阅读到","跳转方式有对应说明");
        for(int i=8;i<38;i++) db.AddJump("j",JumpKind.Bookmark,new(i,0),"甲句。");
        check(db.Jumps("j").Count==Library.JumpLimit && db.Jumps("j")[0].Chapter==37 && db.Jumps("j")[^1].Chapter==18,"每本书最多保留 20 条跳转记录");
        db.ClearJumps("j");
        db.AddJump("j",JumpKind.Search,new(0,1),"丙句。");
        db.ImportLocal(new Book("j","跳转","",[new("第1章",["甲句。乙句。丙句。","尾。"])]));
        check(db.Jumps("j").Single() is {Chapter:0,Row:0,Offset:6},"重新导入后跳转记录落在包含原句的位置");
        db.Delete("j");
        check(db.Jumps("j").Count==0,"移除书籍时一并删除跳转记录");
    }
    static async Task Downloads(Action<bool,string> check)
    {
        var index=Enumerable.Range(1,120).Select(i=>new Chapter($"第{i}章",[],$"https://ok.invalid/{i}")).ToArray();
        var book=new Book("d","离线","",index,"https://ok.invalid","https://ok.invalid/d");
        using var db=new Library(":memory:");
        db.Save(book);
        db.SaveChapter("d",0,index[0] with {Paragraphs=["正文"]});
        db.SaveChapter("d",11,index[11] with {Paragraphs=["正文"]});
        db.SaveChapter("d",30,index[30] with {Paragraphs=["正文"],Url="https://ok.invalid/old"});
        var saved=db.Downloaded(book);
        check(saved.SetEquals([0,11]) && Offline.Missing(book,saved).Length==118,"全书下载跳过已下载章节，网址变化的章节重新下载");
        check(Offline.Missing(book,saved,10) is {Length:49} ahead && ahead[0]==10 && ahead[^1]==59 && Offline.Missing(book,saved,119).SequenceEqual([119]),
            "下载后面 50 章从正在读的章节开始，不越过末章");
        check(Offline.Missing(book,[],10).SequenceEqual(Enumerable.Range(10,50)) && Offline.Missing(book,[],120).Length==0,
            "含当前章的下载范围正好为 50 章，不因缓存而扩大");
        var waits=new List<double>();
        Task Delay(TimeSpan time,CancellationToken ct) { ct.ThrowIfCancellationRequested();waits.Add(time.TotalSeconds);return Task.CompletedTask; }
        async Task<(DownloadReport Report,int[] Tried)> Run(int count,Func<int,int,Exception?> fail,CancellationToken ct=default) {
            var left=new Queue<int>(Enumerable.Range(0,count));
            var tried=new List<int>();
            waits.Clear();
            var report=await Offline.Download(()=>left.Count==0?null:left.Peek(),(i,_)=>{
                tried.Add(i);
                return fail(i,tried.Count(x=>x==i)) is {} ex?Task.FromException(ex):Task.CompletedTask;
            },(_,_)=>left.Dequeue(),Delay,ct);
            return (report,tried.ToArray());
        }
        var busy=new HttpRequestException("busy",null,HttpStatusCode.TooManyRequests);
        var ok=await Run(3,(i,n)=>i==1 && n<3?busy:null);
        check(ok.Report==new DownloadReport(3,0,null) && ok.Tried.SequenceEqual([0,1,1,1,2]) && waits.SequenceEqual([5,20]),"书源限流时逐次延长等待，再继续同一章");
        var refused=await Run(3,(_,_)=>busy);
        check(refused.Report.Stopped?.Contains("限制")==true && refused.Tried.Length==4 && refused.Tried.All(i=>i==0),"持续被拒绝时停止，不再请求后面的章节");
        var gone=await Run(8,(i,_)=>i==2?new HttpRequestException("gone",null,HttpStatusCode.NotFound):null);
        check(gone.Report==new DownloadReport(7,1,null) && waits.Count==0,"单章不存在时跳过，不重复请求");
        var forbidden=new HttpRequestException("pay",null,HttpStatusCode.Forbidden);
        var paid=await Run(6,(i,_)=>i==2?forbidden:null);
        check(paid.Report==new DownloadReport(5,1,null) && paid.Tried.Count(i=>i==2)==1 && waits.Count==0,"单个被拒绝章节直接跳过，不重复访问");
        var blocked=await Run(20,(_,_)=>forbidden);
        check(blocked.Report is {Skipped:5,Stopped:{} why} && why.Contains("限制"),"连续多章被拒绝时按限流处理并停止");
        var broken=await Run(20,(_,_)=>new InvalidDataException("规则"));
        check(broken.Report is {Skipped:5,Stopped:not null} && broken.Tried.Length==5,"连续 5 章无法解析时停止");
        using(var stop=new CancellationTokenSource()) {
            bool cancelled=false;
            try { await Run(5,(i,_)=>{ if(i==2) stop.Cancel(); return null; },stop.Token); } catch(OperationCanceledException) { cancelled=true; }
            check(cancelled,"取消后不再下载下一章");
        }
        waits.Clear();
        var pace=new Pace(TimeSpan.FromSeconds(1),TimeSpan.Zero,Delay);
        await pace.Wait(default);await pace.Wait(default);await pace.Wait(default);
        check(waits.Count==2 && waits[0]>.5 && waits[1]>waits[0],"请求之间保持间隔");
        int pages=0,turns=0;
        using(var client=new HttpClient(new Fake((req,ct)=>{pages++;return new(HttpStatusCode.OK){
            Content=new StringContent($"<article>第{pages}页。</article>"+(pages<3?$"<a id=n href=/c?{pages}>下页</a>":""))};}))) {
            var source=Source.Parse("""
                {"bookSourceName":"分页源","bookSourceUrl":"https://ok.invalid","searchUrl":"/s?q={{key}}",
                 "ruleSearch":{"bookList":"a","name":"text","bookUrl":"href"},"ruleToc":{"chapterList":"a"},
                 "ruleContent":{"content":"article@text","nextContentUrl":"#n@href"}}
                """).Single();
            var loaded=await new Online(client).Load(source,index[0],default,_=>{turns++;return Task.CompletedTask;});
            check(loaded.Paragraphs.Length==3 && pages==3 && turns==3,"一章分多页时，每页都单独限速");
            var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var stalled=new HttpClient(new Fake((_,_)=>new(HttpStatusCode.OK){Content=new StalledContent(release.Task)})) {
                Timeout=TimeSpan.FromMilliseconds(150)
            };
            using var guard=new CancellationTokenSource(TimeSpan.FromSeconds(4));
            bool timedOut=false;
            try { await new Online(stalled).Load(source,index[0],guard.Token); }
            catch(OperationCanceledException) { timedOut=!guard.IsCancellationRequested; }
            finally { release.SetResult(); }
            check(timedOut,"收到响应头后正文卡住也会按页超时，下载队列可继续重试");
        }
        check(db.SaveDownloaded("d",5,index[5] with {Paragraphs=["正文"]}) && db.Downloaded(book).Contains(5),"下载的章节写入书架");
        check(!db.SaveDownloaded("d",120,index[0] with {Paragraphs=["越界"]}),"已变化的目录不能写入越界章节");
        db.Delete("d");
        check(!db.SaveDownloaded("d",6,index[6] with {Paragraphs=["正文"]}) && db.Downloaded(book).Count==0,"书籍移除后，下载中的章节不再写入");
    }
    sealed class StalledContent(Task release):HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream,TransportContext? context)=>release;
        protected override bool TryComputeLength(out long length) { length=0;return false; }
    }
    static async Task Updates(Action<bool,string> check)
    {
        using var db=new Library(":memory:");
        Chapter[] Index(int n)=>Enumerable.Range(1,n).Select(i=>new Chapter($"第{i}章",[],$"https://ok.invalid/{i}")).ToArray();
        Book Make(string id,int n,string source="https://ok.invalid")=>new(id,id,"",Index(n),source,"https://ok.invalid/"+id);
        db.Save(Make("a",3) with {Cover=[1]});
        db.SaveChapter("a",1,Index(3)[1] with {Paragraphs=["正文"]});
        db.Move("a",1,0);
        var before=db.ShelfPosition("a");
        var merged=Offline.Merge(db.Open("a"),Make("a",6));
        check(merged.Chapters.Length==6 && merged.Chapters[1].Paragraphs.Length==1,"合并新目录时保留已下载正文");
        check(db.SaveUpdate(merged,true)==3 && db.SaveUpdate(Offline.Merge(db.Open("a",false),Make("a",8)),true)==2 &&
            db.FindEntry("a") is {Count:8,Fresh:5} && db.ShelfPosition("a")==before && db.Cover("a")!=null,"多次更新累计新增章节数，进度和封面不变");
        db.SaveDownloaded("a",7,Index(8)[7] with {Paragraphs=["最新正文"]});
        db.SaveUpdate(Make("a",8),true);
        check(db.FindEntry("a")?.Fresh==5,"同一批更新重复返回，不会重复累计新增数");
        bool rejected=false;
        try { db.SaveUpdate(Make("a",6),false); } catch(InvalidDataException) { rejected=true; }
        check(rejected && db.FindEntry("a") is {Count:8,Fresh:5} && db.ReadChapter("a",7,Index(8)[7].Url)?.Single()=="最新正文",
            "较慢返回的旧目录不能截断已更新目录和已下载正文");
        var secondCopy=Make("a",9,"https://other.invalid");
        bool differentSource=false;
        try { db.SaveUpdate(secondCopy,true); } catch(InvalidDataException) { differentSource=true; }
        check(differentSource && db.FindEntry("a")?.Count==8,"同链接其他来源的目录不能替换原书");
        var playing=db.Open("a");
        var longer=Offline.Extended(playing,Make("a",9));
        check(longer.Chapters.Length==9 && longer.Chapters[7].Paragraphs.Single()=="最新正文" &&
            ReferenceEquals(Offline.Extended(longer,playing),longer) && ReferenceEquals(Offline.Extended(playing,secondCopy),playing),
            "播放中的书可追加新章节，已读正文和较长的目录不丢失");
        db.MarkOpened("a");
        check(db.FindEntry("a")?.Fresh==0,"打开书籍后清除新增标记");
        foreach(var bad in new[]{Make("a",2),Make("a",9) with {Chapters=Index(9).Reverse().ToArray()}}) {
            bool kept=false;
            try { Offline.Merge(db.Open("a",false),bad); } catch(InvalidDataException) { kept=true; }
            check(kept,"目录缩短或重排时保留本地版本");
        }
        db.Save(Make("b",3));
        db.Save(Make("c",3,"https://other.invalid"));
        var gone=Make("gone",3);
        check(db.SaveUpdate(gone,true)==null && db.FindEntry("gone")==null,"检查期间移除的书不会重新出现");
        var steps=new List<int>();
        int parallel=0,peak=0;
        var results=await Offline.CheckUpdates(db.Shelf(),async (e,pace,ct)=>{
            if(e.Source=="https://ok.invalid") peak=Math.Max(peak,Interlocked.Increment(ref parallel));
            await Task.Delay(10,ct);
            if(e.Source=="https://ok.invalid") Interlocked.Decrement(ref parallel);
            return e.Id switch {"b"=>2,"c"=>throw new HttpRequestException("x",null,HttpStatusCode.BadGateway),_=>0};
        },n=>{lock(steps) steps.Add(n);},default);
        check(results.Single(x=>x.Entry.Id=="b").Added==2 && results.Single(x=>x.Entry.Id=="c").Problem=="书源返回 HTTP 502" &&
            steps.Order().SequenceEqual([1,2,3]) && peak==1,"批量检查逐本报告结果，同一书源不并发请求");
    }
    static void ShelfOrder(Action<bool,string> check)
    {
        using var db=new Library(":memory:");
        db.Save(new Book("a","甲","",[new("一",["正文"])],Cover:[1,2,3]));
        db.Move("a",0,0);
        Thread.Sleep(5);
        db.Save(new Book("b","乙","",[new("一",["正文"])]));
        check(db.Shelf().Select(e=>e.Id).SequenceEqual(["b","a"]),"新导入的书排在书架最前");
        var before=db.ShelfPosition("a");
        Thread.Sleep(5);
        db.MarkOpened("a");
        check(db.Shelf()[0].Id=="a" && db.ShelfPosition("a")==before,"打开书籍只更新打开时间，不改变进度时间");
        check(db.Cover("a")?.Length==3 && db.Cover("b")==null && db.FindEntry("a")?.Title=="甲" && db.FindEntry("无")==null,"按需读取封面和单本信息");
        var source=Source.Parse("""{"bookSourceName":"源","bookSourceUrl":"https://one.invalid"}""").Single();
        db.SaveSources([source]);
        check(db.FindSource(source.Url)?.Name=="源" && db.Sources().Count==1 && db.FindSource("https://none.invalid")==null,"按网址读取单个书源");
        db.RemoveSource(source.Url);
        check(db.Sources().Count==0 && db.FindSource(source.Url)==null,"删除书源后缓存同步更新");
    }
}
