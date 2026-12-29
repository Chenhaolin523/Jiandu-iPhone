using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using ReadBox;

if(args is ["--chapters",var fileToRead]) {
    var imported=Import.Read(fileToRead);
    int count=imported.Chapters.Count(c=>Import.IsHeading(c.Title));
    Console.WriteLine($"Sections {imported.Chapters.Length}, numbered {count}, unique titles {imported.Chapters.DistinctBy(c=>c.Title).Count()}, empty {imported.Chapters.Count(c=>c.Paragraphs.Length==0)}");
    if(fileToRead.EndsWith(".epub")) {
        using var archive=ZipFile.OpenRead(fileToRead);
        var nav=archive.Entries.FirstOrDefault(x=>x.Name=="nav.xhtml");
        if(nav!=null) {
            using var data=nav.Open();
            var labels=System.Xml.Linq.XDocument.Load(data).Descendants().Where(x=>x.Name.LocalName=="a").Select(x=>x.Value.Trim()).ToArray();
            Console.WriteLine($"Navigation labels {labels.Length}, in order {labels.SequenceEqual(imported.Chapters.TakeLast(labels.Length).Select(c=>c.Title))}");
        }
    } else Console.WriteLine("Consecutive export index: "+imported.Chapters.Select((c,i)=>c.Title==$"【{i+1} 第{i+1}章】").All(x=>x));
    return;
}
if(args is ["--url",var link]) {
    using var client=Transport.Client();
    using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(45));
    var pack=await SourcePackage.Download(client,link,timeout.Token);
    int requests=0;
    using var dryRun=new HttpClient(new Fake((request,ct)=>{
        requests++;
        return new(HttpStatusCode.ServiceUnavailable);
    }));
    foreach(var candidate in pack.Items.Where(s=>s.Runnable && s.Rule("searchUrl")!="")) {
        try {await new Online(dryRun).Search(candidate,"测试",default);}
        catch(Exception ex) when(ex is HttpRequestException or InvalidDataException or JsonException or UriFormatException or ArgumentException) {}
    }
    Console.WriteLine($"Offline requests constructed {requests}");
    Console.WriteLine($"Imported {pack.Items.Length}, search candidates {pack.Items.Count(s=>s.Runnable && s.Rule("searchUrl")!="")}, invalid {pack.Errors.Length}");
    return;
}
if (args is ["--inspect",var sourceFile]) {
    try {
        var pack=SourcePackage.Read(sourceFile);
        Console.WriteLine($"共 {pack.Items.Length} 条，重复 {pack.Duplicates} 条，无效 {pack.Errors.Length} 条");
        foreach(var group in pack.Items.GroupBy(s=>s.Report)) Console.WriteLine($"{group.Count()} 条，{group.Key}");
        foreach(var message in pack.Errors.Take(20)) Console.WriteLine(message);
    } catch(Exception ex) {Console.Error.WriteLine("无法读取书源，"+ex.Message); Environment.ExitCode=1;}
    return;
}

if (OperatingSystem.IsWindows()) SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());
else SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_sqlite3());
int passed=0;
void Check(bool pass,string name)
{
    if(!pass) throw new Exception(name);
    Console.WriteLine($"PASS  {++passed}  {name}");
}
var dir=Directory.CreateTempSubdirectory("readbox-check-");
try {
    await RegressionChecks.Run(dir.FullName,Check);
    var samples = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"../../../../Samples"));
    var longBook=Import.Read(Path.Combine(samples,"长文测试.txt"));
    Check(longBook.Chapters.Length==4 && longBook.Chapters.All(c=>c.Paragraphs.Length==42),"随附 TXT 章节和段落数");
    var demo=Import.Read(Path.Combine(samples,"海边的邮局.epub"));
    Check(demo.Title=="海边的邮局" && demo.Chapters.Length==2 && demo.Chapters[1].Paragraphs.Length==3,"随附 EPUB 导入");
    string txt=Path.Combine(dir.FullName,"书.txt");
    var sample="第一章 序幕\r\n第一段。\r\n第二段。\n第二章 终幕\n第三段。";
    File.WriteAllText(txt,sample,Encoding.UTF8);
    var book=Import.Read(txt);
    Check(book.Chapters.Length==2 && book.Chapters[0].Paragraphs.SequenceEqual(new[]{"第一段。","第二段。"}),"中文 TXT 分章和段落");
    Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    File.WriteAllBytes(txt,Encoding.GetEncoding(54936).GetBytes(sample));
    Check(Import.Read(txt).Chapters[1].Paragraphs[0]=="第三段。","GB18030 文本");
    File.WriteAllText(txt,sample,Encoding.Unicode);
    Check(Import.Read(txt).Chapters.Length==2,"UTF-16 BOM");
    string line=new string('人',479)+"🌱"+new string('水',600);
    var longText=Import.Txt("id","name",line).Chapters[0].Paragraphs;
    Check(string.Concat(longText)==line && !longText.Any(p=>char.IsHighSurrogate(p[^1])),"超长文本和 emoji 边界");
    try {Import.Txt("id","name","  ");throw new Exception("empty book accepted");}
    catch(InvalidDataException){Check(true,"拒绝空书");}

    var epub=Path.Combine(dir.FullName,"岛.epub");
    using(var zip=ZipFile.Open(epub,ZipArchiveMode.Create)){
        void Add(string name,string data) {
            using var w=new StreamWriter(zip.CreateEntry(name).Open(),new UTF8Encoding(false));w.Write(data);
        }
        Add("META-INF/container.xml","<container><rootfile full-path='OPS/package.opf'/></container>");
        Add("OPS/package.opf","""
        <package><metadata><title>岛屿</title><creator>小周</creator></metadata>
        <manifest>
        <item id='a' href='Text/a.xhtml' media-type='application/xhtml+xml'/>
        <item id='b' href='Text/b.xhtml' media-type='application/xhtml+xml'/>
        </manifest><spine><itemref idref='b'/><itemref idref='a'/></spine></package>
        """);
        Add("OPS/Text/a.xhtml","<body><p>后文</p></body>");
        Add("OPS/Text/b.xhtml","<body><h1>开头</h1><p>第一句<br/>第二句</p><script>hidden</script><img alt='一盏灯'></body>");
    }
    var eb=Import.Read(epub);
    Check(eb.Title=="岛屿" && eb.Author=="小周" && eb.Chapters[0].Title=="开头" && eb.Chapters[1].Paragraphs[0]=="后文","EPUB 元数据与 spine 顺序");
    Check(eb.Chapters[0].Paragraphs.SequenceEqual(new[]{"第一句","第二句","一盏灯"}),"EPUB 分行、忽略脚本和保留替代文字");
    string path=Path.Combine(dir.FullName,"s.db");
    using(var db=new Library(path)) {
        db.Save(book);db.Group(book.Id,"常读");db.Move(book.Id,0,1);db.Count(book.Id,90);
        db.Save(book);db.Add(book.Id,new(0,1,"第二段"));db.Add(book.Id,new(0,1,"重复书签"));
    }
    using var db2=new Library(path);
    var e=db2.Shelf().Single();
    Check(e.At.Row==1 && e.Group=="常读" && e.Seconds==90 && db2.Open(e.Id).Chapters.Length==2,"SQLite 重启及重复导入保留分组、时间和进度");
    Check(db2.Marks(e.Id).Count==1,"书签去重");
    var local=db2.Export();
    var remote=new Snapshot(1,[new(e.Id,new(1,0,e.At.Modified+1),[new(1,0,"后文")])]);
    var merged=Dav.Merge(local,remote);
    db2.Apply(merged); db2.Apply(local);
    Check(db2.Shelf()[0].At.Chapter==1 && db2.Marks(e.Id).Count==2,"较新进度优先，书签合并幂等");
    var source=Source.Parse("""
    [{"bookSourceName":"样例","bookSourceUrl":"https://books.invalid","bookSourceGroup":"测试",
      "searchUrl":"/search?q={{key}}","exploreUrl":"分类::/cat\n排行::/top",
      "ruleSearch":{"bookList":"@css:.result","name":"a@text","author":"span@text","bookUrl":"a@href"},
      "ruleToc":{"chapterList":"li","chapterName":"a@text","chapterUrl":"a@href"},
      "ruleContent":{"content":"#story@text"}}]
    """).Single();
    db2.SaveSources([source]);
    Check(db2.Sources().Single().Categories().Count()==2,"书源 JSON、分组和发现分类");
    using var fake=new HttpClient(new Fake((req,ct)=> {
        var html=req.RequestUri!.AbsolutePath switch {
            "/search"=>"<div class=result><a href='/b'>光</a><span>小林</span></div>",
            "/b"=>"<li><a href='/p'>第一章</a></li>",
            "/p"=>"<article id=story><p>天亮了。</p><p>鸟儿醒来。</p></article>",
            _=>throw new Exception("unexpected URL")
        };
        return new(HttpStatusCode.OK){Content=new StringContent(html)};
    }));
    var web=new Online(fake);
    var result=(await web.Search(source,"光",default)).Single();
    var found=await web.Details(result,default);
    var text=await web.Load(source,found.Chapters.Single(),default);
    Check(found.Title=="光" && found.Author=="小林" && text.Paragraphs[1]=="鸟儿醒来。","模拟 HTTPS 搜索、目录和正文");
    try {await web.Details(result with{Link="https://other.invalid/"},default);throw new Exception("cross site accepted");}
    catch(InvalidDataException){Check(true,"阻止跨站目录");}
    try {Transport.Https("http://books.invalid");throw new Exception("http accepted");}
    catch(InvalidDataException){Check(true,"拒绝明文 HTTP");}
    using var davHttp=new HttpClient(new Fake((req,ct)=>{
        if(req.Method==HttpMethod.Get) {
            var res=new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(remote,ModelJson.Default.Snapshot))};
            res.Headers.ETag=new("\"ABC\"");return res;
        }
        Check(req.Headers.IfMatch.Single().Tag=="\"ABC\"","WebDAV 条件写入");
        return new(HttpStatusCode.PreconditionFailed);
    }));
    try{await new Dav(davHttp).Sync(local,"https://dav.invalid/a/","tester","dummy",default);throw new Exception("conflict ignored");}
    catch(InvalidDataException){Check(true,"冲突时取消写入");}
    using var first=new HttpClient(new Fake((req,ct)=>{
        if(req.Method==HttpMethod.Get) return new(HttpStatusCode.NotFound);
        Check(req.Headers.IfNoneMatch.Single().Tag=="*" && req.RequestUri!.AbsolutePath=="/a/jiandu-codex-progress-v1.json","首次同步保护和独立文件名");
        return new(HttpStatusCode.Created);
    }));
    await new Dav(first).Sync(local,"https://dav.invalid/a","tester","dummy",default);
    db2.MarkOpened(e.Id,1744000000000L);
    var archive=Path.Combine(dir.FullName,"shelf.zip");
    Check(Backup.Write(db2,archive)==1,"ZIP 导出书架");
    using(var other=new Library(":memory:")) {
        var saved=Backup.Read(archive);
        Check(other.Restore(saved)==1 && other.Open(e.Id).Chapters.Length==2 && other.Marks(e.Id).Count==2 &&
            other.Shelf()[0].Group=="常读","ZIP 恢复正文、书签和分组");
        Check(other.Shelf().Single().LastOpened==1744000000000L,"ZIP 备份还原后独立保留最后打开时间");
        using(var legacy=new Library(":memory:")) {
            legacy.Restore([saved[0] with {Opened=null}]);
            Check(legacy.Shelf().Single().LastOpened==saved[0].At.Modified,"旧备份使用备份中的进度时间，不记为刚打开");
        }
        other.Move(e.Id,0,0);
        Check(other.Restore(saved)==0 && other.Shelf()[0].At.Chapter==0,"重复恢复不覆盖已有书籍");
    }
    try { Backup.Read(epub); throw new Exception("unexpected archive"); }
    catch(InvalidDataException){ Check(true,"拒绝无关压缩包"); }
    await SourceChecks.Run(dir.FullName, Check);
    db2.AddSearchHistory("shelf","三体");
    db2.AddSearchHistory("shelf","岛上来信");
    db2.AddSearchHistory("shelf","三体");
    db2.AddSearchHistory("online","我不是戏神");
    var shelfHist=db2.SearchHistory("shelf");
    var onlineHist=db2.SearchHistory("online");
    Check(shelfHist.SequenceEqual(["三体","岛上来信"]) && onlineHist.SequenceEqual(["我不是戏神"]),
        "搜索历史按最新优先去重且书架与发现隔离");
    db2.DeleteSearchHistory("shelf","三体");
    Check(db2.SearchHistory("shelf").SequenceEqual(["岛上来信"]),"单条删除搜索历史");
    db2.ClearSearchHistory("shelf");
    Check(db2.SearchHistory("shelf").Count==0 && db2.SearchHistory("online").Count==1,"清空搜索历史仅影响当前范围");
    for(int i=0;i<53;i++) db2.AddSearchHistory("online",$"  记录{i}  ");
    db2.AddSearchHistory("online","  ");
    var recent=db2.SearchHistory("online");
    Check(recent.Count==50 && recent[0]=="记录52" && recent[^1]=="记录3","最近五十条历史全部可见，空白不入库");
    Check(db2.DeleteSearchHistory("online","记录31") && !db2.DeleteSearchHistory("online","记录31") &&
        db2.SearchHistory("online").Count==49,"单条删除只生效一次，其他搜索记录不受影响");
    Check(db2.ShelfIds().Contains(e.Id) && db2.ShelfPosition(e.Id)==db2.Shelf().Single().At,"搜索结果的书架状态与实际阅读进度一致");
    db2.Delete(e.Id);
    Check(!db2.ShelfIds().Contains(e.Id) && db2.ShelfPosition(e.Id)==null && db2.SearchHistory("online").Count==49,
        "移除后搜索结果回到未入架状态并保留搜索历史");
    Check(db2.Shelf().Count==0 && db2.Marks(e.Id).Count==0,"删除书籍和关联书签");
    Console.WriteLine($"{passed} checks passed");
} finally {dir.Delete(true);}

sealed class Fake(Func<HttpRequestMessage,CancellationToken,HttpResponseMessage> reply):HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct) => Task.FromResult(reply(req,ct));
}