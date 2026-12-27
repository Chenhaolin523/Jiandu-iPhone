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
        string path=Path.Combine(folder,"storage.db");
        using var library=new Library(path);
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