using Foundation;
using AVFoundation;
using PdfKit;
using UIKit;
using ReadBox;
using static State;

static class Screens
{
    static Task<T> Storage<T>(Func<Library,T> run,CancellationToken token)=>Task.Run(()=>{
        using var db=new Library(State.DatabasePath);
        token.ThrowIfCancellationRequested();
        return run(db);
    },token);
    static Book ReadBookFile(string path,CancellationToken ct)
    {
        if(Path.GetExtension(path).Equals(".pdf",StringComparison.OrdinalIgnoreCase))
            return ReadPdf(path,ct);
        return Import.Read(path);
    }
    static Book ReadPdf(string path,CancellationToken ct)
    {
        if(new FileInfo(path).Length>24*1024*1024) throw new InvalidDataException("目前支持 24 MB 以内的书籍。");
        string id;
        using(var fs=File.OpenRead(path))
            id=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs));
        using var url=NSUrl.FromFilename(path);
        using var doc=new PdfDocument(url);
        if(doc.IsLocked) throw new InvalidDataException("此 PDF 已加密，请先解除密码保护。");
        var sb=new System.Text.StringBuilder();
        nint pages=(nint)doc.PageCount;
        for(nint i=0;i<pages;i++) {
            ct.ThrowIfCancellationRequested();
            using var page=doc.GetPage(i);
            var text=page?.Text;
            if(string.IsNullOrWhiteSpace(text)) continue;
            if(text.Length>20*1024*1024-sb.Length-2) throw new InvalidDataException("PDF 提取的文字过多，请分册导入。");
            sb.AppendLine(text); sb.AppendLine();
        }
        if(sb.Length==0) throw new InvalidDataException("此 PDF 未包含可提取文字（可能是扫描版）。");
        string name=Path.GetFileNameWithoutExtension(path);
        string? Attr(string key)=>(doc.DocumentAttributes?[new NSString(key)] as NSString)?.ToString().Trim();
        string title=Attr("Title") is {Length:>0} t?t:name;
        string author=Attr("Author")??"";
        return Import.Txt(id,title,sb.ToString()) with {Author=author};
    }
    // Do not let managed exceptions unwind through the native coordination callback.
    static Book ReadDocument(NSUrl url,CancellationToken ct)
    {
        if(!url.IsFileUrl || url.Path is not string path || !Import.IsSupported(path))
            throw new InvalidDataException("请选择支持的电子书格式（TXT、EPUB、MOBI、AZW3、PDF、DOCX、FB2、HTML、MD 或 RTF）。");
        bool access=url.StartAccessingSecurityScopedResource();
        try {
            using var coordinator=new NSFileCoordinator();
            using var cancel=ct.Register(coordinator.Cancel);
            Book? result=null;
            Exception? failure=null;
            coordinator.CoordinateRead(url,0,out var error,local=>{
                try {
                    ct.ThrowIfCancellationRequested();
                    if(local.Path is not string file) throw new IOException("文件位置不可用。");
                    result=ReadBookFile(file,ct);
                } catch(Exception ex) {failure=ex;}
            });
            ct.ThrowIfCancellationRequested();
            if(error!=null) throw new IOException("无法读取文件，请确认云端文件已下载并可访问。"+error.LocalizedDescription);
            if(failure!=null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            return result??throw new IOException("未取得文件，请在「文件」中下载后重试。");
        } finally {if(access) url.StopAccessingSecurityScopedResource();}
    }
    public static Task<Book> ImportDocument(NSUrl url,CancellationToken ct)=>ImportBook(()=>ReadDocument(url,ct),ct);
    static async Task<Book> ImportBook(Func<Book> read,CancellationToken ct)
    {
        var book=await Task.Run(read,ct);
        await Storage(db=>{db.ImportLocal(book);return true;},ct);
        return book;
    }
    static void OpenDetail(Page page,string id)=>page.Work("正在读取目录",async ct=>{
        var book=await Storage(db=>db.Open(id,false),ct);
        ct.ThrowIfCancellationRequested();
        if(page.NavigationController?.TopViewController==page) page.Push(Detail(book));
    });
    public static Page Shelf()
    {
        string filter="",group="";
        return new Page("书架",p=> {
            if(p.ImportResult is {} last) p.Add("外部导入结果",()=>p.Ask(last.Summary,last.Detail,"知道了",()=>{
                p.ImportResult=null;p.Refresh();
            }),last.Summary);
            p.Add("导入本地书籍",()=>p.Pick(true,async (path,ct)=> {
                var book=await ImportBook(()=>ReadBookFile(path,ct),ct);
                ct.ThrowIfCancellationRequested();
                p.Refresh();
                UI.Say($"已导入{book.Title}，共{book.Chapters.Length}章");
            }),"TXT、EPUB、MOBI、AZW3、PDF、DOCX 等",symbol:"square.and.arrow.down");
            var all=Db.Shelf();
            p.Add("搜索图书",()=>p.Input("搜索书架","输入书名或作者，留空显示全部",filter,t=>{
                filter=t;group="";p.Refresh();
                UI.Say($"找到 {all.Count(e=>e.Matches(filter))} 本书");
            }),filter==""?"按书名或作者搜索书架":filter,symbol:"magnifyingglass");
            if(filter!="") p.Add("清除搜索",()=>{filter="";p.Refresh();},symbol:"xmark.circle");
            var groups=all.Select(x=>x.Group).Where(x=>x!="").Distinct().ToList();
            if (groups.Count>0 || group!="") p.Add("选择分组",()=>p.Push(new Page("分组",q=> {
                foreach(var g in groups.Prepend("")) q.Add(g==""?"所有分组":g,()=>{group=g;q.Back();},selected:g==group);
            })),group==""?"所有分组":group,symbol:"folder");
            var entries=all.Where(x=>(group==""||x.Group==group) &&
                x.Matches(filter)).ToArray();
            p.Header($"我的书籍，{entries.Length} 本");
            foreach (var e in entries) {
                var desc=string.Join("，",new[]{e.Author,e.Group,e.At.Modified==0 ? $"未读，共 {e.Count} 章":
                    $"第 {Math.Min(e.Count,e.At.Chapter+1)} 章，共 {e.Count} 章，第 {e.At.Row+1} 段"}.Where(s=>s!=""));
                void Open(string target)=>p.Work("正在打开图书",async ct=>{
                    var b=await Storage(db=>db.Open(e.Id,false),ct);
                    int c=Math.Clamp(e.At.Chapter,0,b.Chapters.Length-1);
                    if(target=="阅读") await EnsureChapter(b,c,ct);
                    ct.ThrowIfCancellationRequested();
                    if(p.NavigationController?.TopViewController!=p) return;
                    void Choose(Page q,int section,int r)=>Read(q,b,section,r);
                    p.Push(target switch {
                        "目录"=>Contents(b,Choose),"书签"=>Marks(b,Choose),
                        "详情"=>Detail(b),_=>new Reader(b,c,e.At.Row)
                    });
                });
                var options=new List<Page.Option> {
                    new("图书详情",()=>Open("详情")),new("目录",()=>Open("目录")),new("书签",()=>Open("书签")),
                    new("更改分组",()=>p.Input("分组名称","清空即可取消分组",e.Group,g=>{Db.Group(e.Id,g);p.Refresh();}))
                };
                if(e.Source!="") options.Add(new("切换书源",()=>SearchBox(p,e.Title,e)));
                options.Add(new("从书架移除",()=>p.Ask("移除《"+e.Title+"》？","将删除本机正文、进度和书签，原文件不受影响。","移除",()=>{
                    Db.Delete(e.Id);p.Refresh();UI.Say("已移除");
                },true),true));
                p.Add(e.Title,()=>Open("阅读"),desc+"，已读 "+Duration(e.Seconds),e.Cover,options:options.ToArray(),symbol:e.Cover is {Length:>0}?null:"book.closed");
            }
        });
    }

    static Page Detail(Book b) => new("图书详情",p=> {
        string id=b.Id;
        var e=Db.Shelf().Single(x=>x.Id==id);
        int chapter=Math.Clamp(e.At.Chapter,0,b.Chapters.Length-1);
        p.Header(b.Title);
        if(!string.IsNullOrWhiteSpace(b.Author)) p.Add("作者",null,b.Author,symbol:"person");
        p.Add("简介",null,string.IsNullOrWhiteSpace(b.Intro)?"无":b.Intro,symbol:"text.alignleft");
        p.Add(e.At.Modified==0?"开始阅读":"继续阅读",()=>Read(p,b,chapter,e.At.Row),b.Chapters[chapter].Title,symbol:"book.fill");
        p.Add("目录",()=>p.Push(Contents(b,(q,c,r)=>Read(q,b,c,r))),$"共 {e.Count} 章",symbol:"list.bullet");
        p.Add("书签",()=>p.Push(Marks(b,(q,c,r)=>Read(q,b,c,r))),$"{Db.Marks(id).Count} 个",symbol:"bookmark");
        p.Add("更改分组",()=>p.Input("分组名称","清空即可取消分组",e.Group,g=>{ Db.Group(id,g);p.Refresh(); }),e.Group,symbol:"folder");
        if (b.Source!="") {
            p.Add("检查目录更新",()=>p.Work("正在更新目录",async ct=>{
                var src=Db.Sources().SingleOrDefault(s=>s.Url==b.Source) ?? throw new InvalidDataException("请重新导入对应书源。");
                var fresh=await Web.Details(new Result(src,b.Title,b.Author,b.Url,b.Intro),ct);
                if (fresh.Chapters.Length < b.Chapters.Length || b.Chapters.Where((c,i)=>fresh.Chapters[i].Url!=c.Url).Any())
                    throw new InvalidDataException("目录发生重排，已保留本地版本，避免进度错位。");
                b.Chapters.CopyTo(fresh.Chapters,0);
                int added=fresh.Chapters.Length-b.Chapters.Length;
                await Storage(db=>{db.Save(fresh);return true;},ct);
                b=fresh;p.Refresh();UI.Say($"新增{added}章");
            }),symbol:"arrow.clockwise");
            p.Add("切换书源",()=>SearchBox(p,b.Title,e,excludeSourceUrl:b.Source),"查找其他版本，原书仍会保留",symbol:"arrow.triangle.2.circlepath");
        }
        p.Add("阅读时长",null,Duration(e.Seconds),symbol:"clock");
        p.Add("从书架移除",()=>p.Ask("移除此书？","会删除此书在本机的正文、进度和书签，原文件不受影响。","移除",()=>{
            Db.Delete(id);p.Back();
        },true));
    });
    static string Duration(long seconds) => $"{seconds/60} 分 {seconds%60} 秒";
    static void Read(Page p,Book book,int c,int r) => p.Work("正在打开章节",async ct=> {
        await EnsureChapter(book,c,ct);
        ct.ThrowIfCancellationRequested();
        if(p.NavigationController?.TopViewController==p) p.Push(new Reader(book,c,r));
    });
    public static async Task EnsureChapter(Book b,int c,CancellationToken ct)
    {
        if (b.Chapters[c].Paragraphs.Length!=0) return;
        var cached=await Storage(db=>db.ReadChapter(b.Id,c,b.Chapters[c].Url),ct);
        ct.ThrowIfCancellationRequested();
        if(cached!=null) { b.Chapters[c]=b.Chapters[c] with {Paragraphs=cached};return; }
        if(b.Source=="") throw new InvalidDataException("本地章节缺失，请重新导入此书。");
        var source=Db.Sources().SingleOrDefault(s=>s.Url==b.Source) ?? throw new InvalidDataException("请先恢复对应书源。");
        var loaded=await Web.Load(source,b.Chapters[c],ct);
        ct.ThrowIfCancellationRequested();
        await Storage(db=>{db.SaveChapter(b.Id,c,loaded);return true;},ct);
        b.Chapters[c]=loaded;
    }
    public static Page Contents(Book b,Action<Page,int,int> choose) => new("目录",p=>{
        for(int i=0;i<b.Chapters.Length;i++){
            int c=i;
            p.Add(b.Chapters[c].Title,()=>choose(p,c,0));
        }
    });
    public static Page Marks(Book b,Action<Page,int,int> choose) => new("书签",p=>{
        foreach(var mark in Db.Marks(b.Id).Where(m=>m.Chapter<b.Chapters.Length))
            p.Add($"{b.Chapters[mark.Chapter].Title}，第 {mark.Row+1} 段",()=>choose(p,mark.Chapter,mark.Row),mark.Label);
        if (Db.Marks(b.Id).Count==0) p.Add("阅读时选择段落即可添加书签");
    });

    public static Page Settings()=>new("设置",p=>{
        p.Add("阅读与听书",()=>p.Push(Preferences()),symbol:"textformat.size");
        p.Add("书源管理",()=>p.Push(Sources()),symbol:"globe");
        p.Add("备份与恢复",()=>p.Push(Backups()),symbol:"externaldrive");
        p.Add("WebDAV 同步",()=>p.Push(Sync()),symbol:"icloud");
        p.Add("阅读历史",()=>p.Push(new Page("阅读历史",q=> {
            foreach(var entry in Db.Shelf().Where(e=>e.At.Modified>0))
                q.Add(entry.Title,()=>OpenDetail(q,entry.Id),DateTimeOffset.FromUnixTimeMilliseconds(entry.At.Modified)
                    .LocalDateTime.ToString("g")+"，"+Duration(entry.Seconds),symbol:"book.closed");
        })),symbol:"clock");
        p.Header("使用帮助");
        p.Add("阅读正文时，点按段落打开操作。旁白用户也可以通过转子选择书签和朗读。");
        p.Add("阅读样式跟随系统字体和显示设置。应用朗读由你主动启动，锁屏可继续，离开正文会停止。");
    });

    public static int Option(string key,int count)=>Math.Clamp((int)Prefs.IntForKey(key),0,count-1);
    public static readonly int[] Minutes=[0,10,20,30,60];
    // 5% to 100% in 5% steps: 40% = DefaultSpeechRate (0.50), 60% = previous max (0.62), 100% = MaximumSpeechRate (1.00).
    public static readonly float[] Speeds=[
        .25f,.30f,.335f,.37f,.40f,.43f,.465f,AVSpeechUtterance.DefaultSpeechRate,
        .53f,.56f,.59f,.62f,.665f,.71f,.755f,.80f,.85f,.90f,.95f,AVSpeechUtterance.MaximumSpeechRate
    ];
    public static int SpeechPercent {
        get {
            int raw=(int)Prefs.IntForKey("speechPercent");
            if(raw>0) return Math.Clamp((int)Math.Round(raw/5.0)*5,5,100);
            return new[]{40,30,50,50,60}[Option("speed",5)];
        }
    }
    static int SpeedIndex=>Math.Clamp(SpeechPercent/5-1,0,Speeds.Length-1);
    public static float Rate=>Speeds[SpeedIndex];
    public static Page Preferences()=>new("阅读与听书",p=> {
        void Choice(string label,string key,string[] options) {
            int current=Option(key,options.Length);
            p.Add(label,()=>p.Push(new Page(label,q=> {
                for(int i=0;i<options.Length;i++) {
                    int n=i;
                    q.Add(options[i],()=>{Prefs.SetInt(n,key);q.Back();},selected:n==current);
                }
            })),options[current]);
        }
        Choice("正文字号","font",["跟随系统","放大一级","放大两级"]);
        Choice("阅读背景","paper",["跟随系统","浅色","深色"]);
        Choice("阅读方式","mode",["连续滚动","按屏滚动，保留上下文"]);
        p.Add("朗读速度",()=>p.Push(new Page("朗读速度",q=>{
            for(int v=5;v<=100;v+=5) {
                int value=v;
                q.Add(value+"%",()=>{Prefs.SetInt(value,"speechPercent");q.Back();},
                    value==40?"系统默认":value==60?"原版最快":value==100?"系统上限":null,selected:value==SpeechPercent);
            }
        })),SpeechPercent+"%",adjust:up=>{
            int next=Math.Clamp(SpeechPercent+(up?5:-5),5,100);
            if(next==SpeechPercent) return null;
            Prefs.SetInt(next,"speechPercent");
            UI.Haptic();
            return next+"%";
        },hint:"上下轻扫以 5% 调整语速，轻点两下选择档位");
        var voices=AVSpeechSynthesisVoice.GetSpeechVoices()
            .Where(v=>v.Language.StartsWith("zh",StringComparison.OrdinalIgnoreCase) || v.Language.StartsWith("yue"))
            .OrderBy(v=>v.Language).ThenBy(v=>v.Name).ToArray();
        var selected=voices.FirstOrDefault(v=>v.Identifier==Prefs.StringForKey("voice"));
        string Label(AVSpeechSynthesisVoice voice)=>voice.Name+"，"+voice.Language+
            ((int)voice.Quality switch {2=>"，增强版",3=>"，优质版",_=>""});
        p.Add("朗读声音",()=>p.Push(new Page("朗读声音",q=>{
            q.Add("系统默认普通话",()=>{Prefs.RemoveObject("voice");q.Back();},selected:selected==null);
            foreach(var v in voices) q.Add(Label(v),()=>{Prefs.SetString(v.Identifier,"voice");q.Back();},selected:v==selected);
        })),selected==null?"系统默认普通话":Label(selected));
        Choice("定时停止","sleep",Minutes.Select(x=>x==0?"关闭":$"{x} 分钟").ToArray());
    });

    static Page Backups()=>new("备份与恢复",p=>{
        p.Add("导出书架备份",()=>p.Work("正在整理书架",async ct=>{
            if(Db.Shelf().Count==0) throw new InvalidDataException("书架为空。");
            var file=Path.Combine(Path.GetTempPath(),$"ReadBox-{Guid.NewGuid():N}.zip");
            try {
                var dbPath=State.DatabasePath;
                await Task.Run(()=>{using var copy=new Library(dbPath); Backup.Write(copy,file);},ct);
                ct.ThrowIfCancellationRequested();
                var picker=new UIDocumentPickerViewController([NSUrl.FromFilename(file)],true);
                picker.DidPickDocumentAtUrls+=(_,_)=>{File.Delete(file);UI.Say("备份已导出");};
                picker.WasCancelled+=(_,_)=>File.Delete(file);
                p.PresentViewController(picker,UI.Animate,null);
            } catch { File.Delete(file);throw; }
        }),"包含本地正文、已缓存章节、分组、进度和书签。文件未加密，请保存在私人目录。");
        p.Add("从 ReadBox ZIP 恢复",()=>p.Pick(false,async (file,ct)=>{
            var items=await Task.Run(()=>Backup.Read(file),ct);
            ct.ThrowIfCancellationRequested();
            p.Ask("恢复书架？",$"备份中有 {items.Count} 本书。已有书籍会跳过。","恢复",()=>p.Work("正在恢复书架",async token=>{
                int count=await Storage(db=>db.Restore(items),token);
                p.Notice("恢复完成",$"已恢复 {count} 本书");
            }));
        },true),"仅导入自己创建的备份。需要另行导入在线书源。");
    });

    static Page Sync()=>new("WebDAV 同步",p=>{
        string folder=Prefs.StringForKey("folder")??"",account=Prefs.StringForKey("account")??"";
        p.Add("服务器目录",()=>p.Input("服务器目录","已存在的 HTTPS 文件夹",folder,v=>{
            Transport.Https(v); Prefs.SetString(v,"folder");p.Refresh();
        }),folder);
        p.Add("用户名",()=>p.Input("用户名","输入 WebDAV 用户名",account,v=>{Prefs.SetString(v,"account");p.Refresh();}),account);
        p.Add("合并进度与书签",()=> {
            if (folder==""||account=="") {p.Notice("请先设置服务器目录和用户名");return;}
            p.Input("应用专用密码","只用于本次同步，不保存密码。","",secret=>p.Work("正在合并进度",async ct=>{
                var dav=new Dav(Http);
                var merged=await dav.Sync(Db.Export(),folder,account,secret,ct);
                ct.ThrowIfCancellationRequested();
                Db.Apply(merged);
                if(dav.DownloadOnly) p.Notice("仅合并到本机","服务器没有提供强 ETag。为防止覆盖其他设备的进度，本次未上传。");
                else p.Notice("同步完成","已合并相同书籍的进度和书签。");
            }),true);
        });
        p.Add("同步会上传书籍标识、位置、时间和书签摘录。进度以较新的为准，书签取并集，已删除书签可能重新出现。不会上传书籍文件或书源。");
    });

    static void Link(Page p)=>p.Input("从链接导入书源","粘贴可信的 HTTPS 书源 JSON 直链","",url=>
        p.Work("正在下载书源",async ct=>{
            using var client=Transport.Client();
            PreviewSources(p,await SourcePackage.Download(client,url,ct),ct);
        }));
    static void PreviewSources(Page p,SourcePackage package,CancellationToken ct)
    {
            ct.ThrowIfCancellationRequested();
            var existing=Db.Sources().Select(x=>x.Url).ToHashSet();
            var fresh=package.Items.Where(x=>!existing.Contains(x.Url)).ToArray();
            int savedOnly=package.Items.Count(s=>!s.Runnable);
            p.Push(new Page("导入检查",q=>{
                q.Header($"共 {package.Items.Length} 个书源，新增 {fresh.Length} 个，已有 {package.Items.Length-fresh.Length} 个");
                q.Add($"仅保存 {savedOnly} 个，其余需实际验证。文件内重复 {package.Duplicates} 个，保留首条。无效 {package.Errors.Length} 个。");
                void Save(Source[] items) {
                    Db.SaveSources(items);q.Back();UI.Say($"已保存 {items.Length} 个书源");
                }
                if(fresh.Length>0) q.Add("仅导入新增书源",()=>Save(fresh),"保留本机已有规则");
                if(fresh.Length<package.Items.Length) q.Add("全部导入并覆盖已有书源",()=>q.Ask("覆盖同网址的书源？",
                    "将替换本机对应的规则、分组和启用状态。","覆盖",()=>Save(package.Items),true));
                q.Add("取消导入",q.Back);
                if(package.Errors.Length>0) q.Add("查看格式错误",()=>q.Push(new Page("格式错误",r=>{
                    foreach(var error in package.Errors) r.Add(error);
                })));
                q.Header("规则检查");
                foreach(var s in package.Items) q.Add(s.Name,null,(existing.Contains(s.Url)?"已有，":"新增，")+s.Report);
            }));
    }
    static void CheckAllSources(Page p)
    {
        var all=Db.Sources();
        if(all.Count==0) { p.Notice("暂无书源","请先导入或新建书源。"); return; }
        long lastPrompt=0;
        p.Work($"正在检查 {all.Count} 个书源",async ct=>{
            var results=await Web.CheckAll(all,ct,(done,total)=>{
                long now=Environment.TickCount64;
                if(done==total || now-Volatile.Read(ref lastPrompt)>=300) {
                    Volatile.Write(ref lastPrompt,now);
                    p.BeginInvokeOnMainThread(()=>p.UpdateStatus($"正在检查书源（{done}/{total}）"));
                }
            });
            ct.ThrowIfCancellationRequested();
            var invalid=results.Where(x=>x.Status==SourceStatus.Invalid).ToArray();
            var review=results.Where(x=>x.Status==SourceStatus.Review).ToArray();
            int reachable=results.Count(x=>x.Status==SourceStatus.Reachable);
            int skipped=results.Count(x=>x.Status==SourceStatus.Disabled);
            string summary=$"共 {all.Count} 个书源，入口可访问 {reachable} 个，无效 {invalid.Length} 个，待复查 {review.Length} 个，停用跳过 {skipped} 个。"+
                "\n仅检测入口响应和规则完整性。待复查和已停用的书源不会被批量删除。";
            if(invalid.Length>0)
                summary+="\n\n"+string.Join("\n",invalid.Take(4).Select(x=>$"{x.Source.Name}，{x.Reason}"));
            void ConfirmDelete(Page owner) {
                owner.Ask($"删除全部 {invalid.Length} 个无效书源？",
                    "范围包括缺少必要规则，或搜索入口和首页均返回 404 或 410 的书源。删除后无法加载对应书籍未缓存的章节。建议先导出备份。","删除",()=>{
                        int count=Db.RemoveInvalidSources(invalid);
                        UI.Haptic();
                        if(owner!=p) owner.Back();
                        p.Refresh();
                        UI.Say($"已删除 {count} 个书源");
                    },true);
            }
            p.BeginInvokeOnMainThread(()=>{
                if(!p.IsViewLoaded || p.View?.Window==null || p.PresentedViewController!=null) return;
                var alert=UIAlertController.Create("书源可用性检查结果",summary,UIAlertControllerStyle.Alert);
                if(invalid.Length>0 || review.Length>0) {
                    alert.AddAction(UIAlertAction.Create("查看检查明细",UIAlertActionStyle.Default,_=>p.Push(new Page("书源检查明细",q=>{
                        if(invalid.Length>0) {
                            q.Add($"删除所有无效源（{invalid.Length} 个）",()=>ConfirmDelete(q),symbol:"trash");
                            q.Header($"无效书源（{invalid.Length} 个）");
                            foreach(var bad in invalid) q.Add(bad.Source.Name,null,bad.Reason);
                        }
                        if(review.Length>0) {
                            q.Header($"待复查（{review.Length} 个，不会批量删除）");
                            foreach(var item in review) q.Add(item.Source.Name,null,item.Reason);
                        }
                    }))));
                }
                if(invalid.Length>0)
                    alert.AddAction(UIAlertAction.Create($"删除所有无效源（{invalid.Length} 个）",UIAlertActionStyle.Destructive,
                        _=>p.BeginInvokeOnMainThread(()=>ConfirmDelete(p))));
                alert.AddAction(UIAlertAction.Create("好",UIAlertActionStyle.Cancel,null));
                p.PresentViewController(alert,UI.Animate,null);
            });
        },timeoutSeconds:180);
    }
    public static Page Sources()=>new("书源管理",p=>{
        p.Add("从链接导入书源",()=>Link(p),"HTTPS 书源 JSON 直链",symbol:"link");
        p.Add("导入书源",()=>p.Pick(false,async (file,ct)=>{
            PreviewSources(p,await Task.Run(()=>SourcePackage.Read(file),ct),ct);
        },sources:true),"支持阅读 JSON 或备份 ZIP。请只导入可信且获授权的书源。",symbol:"doc.badge.plus");
        p.Add("新建书源",()=>p.Push(new Editor(null)),symbol:"plus.circle");
        var all=Db.Sources();
        if(all.Count>0) p.Add("检查所有书源可用性",()=>CheckAllSources(p),$"共 {all.Count} 个书源，检测规则并用“测试”请求搜索或发现入口",symbol:"checkmark.shield");
        if(all.Count>0) p.Add("导出全部书源",()=>p.Ask("导出未加密的 JSON？",
            "原始字段可能包含登录信息、请求头和脚本。请保存在私人目录。","导出",()=>p.Work("正在导出",async ct=>{
                var file=Path.Combine(Path.GetTempPath(),$"bookSource-{Guid.NewGuid():N}.json");
                try {
                    await File.WriteAllTextAsync(file,SourcePackage.Export(all),ct);
                    ct.ThrowIfCancellationRequested();
                    var picker=new UIDocumentPickerViewController([NSUrl.FromFilename(file)],true);
                    picker.DidPickDocumentAtUrls+=(_,_)=>{File.Delete(file);UI.Say("书源已导出");};
                    picker.WasCancelled+=(_,_)=>File.Delete(file);
                    p.PresentViewController(picker,UI.Animate,null);
                } catch {File.Delete(file);throw;}
            })), $"共 {all.Count} 个，包含已停用的书源");
        foreach(var g in all.GroupBy(s=>s.Group)) {
            p.Header(g.Key==""?"未分组":g.Key);
            foreach(var source in g) {
                var src=source;
                var options=new Page.Option[] {
                    new(src.Enabled?"停用书源":"启用书源",()=>{
                        Db.SaveSources([src.Toggle()]);
                        p.Refresh();
                        UI.Say(src.Enabled?$"已停用{src.Name}":$"已启用{src.Name}");
                    }),
                    new("删除书源",()=>p.Ask($"删除书源「{src.Name}」？","尚未缓存的章节将无法加载。","删除",()=>{
                        Db.RemoveSource(src.Url);
                        p.Refresh();
                        UI.Say($"已删除{src.Name}");
                    },true),true)
                };
                p.Add(src.Name,()=>p.Push(new Page(src.Name,q=>{
                    var s=Db.Sources().Single(x=>x.Url==src.Url);
                    q.Header(s.Report);
                    q.Add("书源网址",null,s.Url);
                    q.Add(s.Enabled?"停用书源":"启用书源",()=>{Db.SaveSources([s.Toggle()]);q.Refresh();UI.Say(s.Enabled?"已停用":"已启用");});
                    q.Add("编辑 JSON 和分组",()=>q.Push(new Editor(s)));
                    if(s.Runnable) {
                        if(s.Rule("searchUrl")!="") q.Add("验证搜索规则",()=>SearchBox(q,only:s));
                        q.Add("检测首页连接",()=>q.Work("正在检测",async ct=>{
                            await Web.Test(s,ct);q.Notice("首页可访问","搜索、目录和正文规则需另行验证。");
                        }));
                    }
                    q.Add("移除书源",()=>q.Ask("移除书源？","尚未缓存的章节将无法加载。","移除",()=>{Db.RemoveSource(s.Url);q.Back();},true));
                })),src.Report,options:options);
            }
        }
    });

    static readonly string[] ScopeLabels=["全部","按书名","按作者"];
    static SearchScope CurrentScope=>(SearchScope)Option("searchScope",ScopeLabels.Length);
    static string ScopeLabel(SearchScope scope)=>ScopeLabels[(int)scope];
    static string TrimIntro(string intro,int max=72)
    {
        var clean=string.Join(" ",intro.Split(['\r','\n'],StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if(clean.Length<=max) return clean;
        int len=max;
        if(len<clean.Length && char.IsLowSurrogate(clean[len])) len--;
        return clean[..len]+"…";
    }
    public static Page Discover()=>new("发现",p=>{
        p.Add("多书源搜索",()=>SearchBox(p),$"当前范围：{ScopeLabel(CurrentScope)}",symbol:"magnifyingglass");
        p.Add("搜索范围",()=>p.Push(new Page("搜索范围",q=>{
            for(int i=0;i<ScopeLabels.Length;i++) {
                int n=i;
                q.Add(ScopeLabels[n],()=>{Prefs.SetInt(n,"searchScope");q.Back();},selected:n==(int)CurrentScope);
            }
        })),ScopeLabel(CurrentScope),symbol:"line.3.horizontal.decrease.circle",adjust:up=>{
            int next=Math.Clamp((int)CurrentScope+(up?1:-1),0,ScopeLabels.Length-1);
            if(next==(int)CurrentScope) return null;
            Prefs.SetInt(next,"searchScope");
            UI.Haptic();
            return ScopeLabels[next];
        },hint:"上下轻扫切换全部、按书名或按作者搜索");
        var sources=Db.Sources().Where(s=>s.Runnable).ToList();
        if (sources.Count==0) p.Add("暂无可用的文字书源，请在「设置 → 书源管理」中导入或查看原因。");
        foreach(var src in sources) {
            p.Header(src.Name);
            if(src.Rule("searchUrl")!="") p.Add("在此书源搜索",()=>SearchBox(p,only:src),src.Name,symbol:"magnifyingglass");
            foreach(var option in src.Categories())
                p.Add(option.Name,()=>Find(p,[src],"",option.Url,null,SearchScope.All));
        }
    });
    static void SearchBox(Page p,string term="",Entry? previous=null,Source? only=null,string? excludeSourceUrl=null)
    {
        Source[] all=only==null ? Db.Sources().Where(s=>excludeSourceUrl==null || s.Url!=excludeSourceUrl).ToArray():[only];
        var sources=all.Where(s=>s.Runnable && s.Rule("searchUrl")!="").ToArray();
        if(sources.Length==0) {
            string msg=excludeSourceUrl!=null?"当前没有其他可用的书源。":all.Length==0?"请前往「设置 → 书源管理」导入书源。":"请前往「设置 → 书源管理」检查启用状态、HTTPS 地址和搜索规则。";
            p.Notice("暂无可搜索的书源",msg);return;
        }
        var scope=only!=null || excludeSourceUrl!=null ? SearchScope.All : CurrentScope;
        if(!string.IsNullOrWhiteSpace(term) && excludeSourceUrl!=null) {
            Find(p,sources,term,null,previous,SearchScope.Title);
            return;
        }
        string title=only?.Name??"多书源搜索";
        string scopeNote=scope==SearchScope.All?"":$"，范围：{ScopeLabel(scope)}";
        p.Input(title,$"联网搜索 {sources.Length} 个书源{scopeNote}，跳过 {all.Length-sources.Length} 个不可用书源",term,q=>{
            if(q!="") Find(p,sources,q,null,previous,scope);
        });
    }
    static async Task<Book> SaveToShelf(Book book,Entry? previous,CancellationToken ct)
    {
        var existing=Db.Shelf().Any(e=>e.Id==book.Id);
        if(!existing) await Storage(db=>{db.Save(book);return true;},ct);
        if(previous!=null && !existing) {
            var old=(await Storage(db=>db.Open(previous.Id,false),ct)).Chapters;
            if(previous.At.Chapter<old.Length) {
                int n=Array.FindIndex(book.Chapters,c=>c.Title==old[previous.At.Chapter].Title);
                if(n>=0) Db.Move(book.Id,n,0);
            }
        }
        ct.ThrowIfCancellationRequested();
        return existing?await Storage(db=>db.Open(book.Id,false),ct):book;
    }
    static void Find(Page p,Source[] sources,string q,string? category,Entry? previous,SearchScope initialScope)
    {
        bool searching=true;
        int finished=0;
        var syncLock=new object();
        var liveBooks=new List<Result>();
        var liveErrors=new List<string>();
        string filter="";
        SearchScope activeScope=initialScope;
        Page? results=null;
        long lastUiRefresh=0;
        int refreshScheduled=0;
        void ScheduleRefresh(bool force=false)
        {
            if(results==null) return;
            long now=Environment.TickCount64;
            if(!force && now-Volatile.Read(ref lastUiRefresh)<350) return;
            if(Interlocked.Exchange(ref refreshScheduled,1)!=0 && !force) return;
            results.BeginInvokeOnMainThread(()=>{
                Volatile.Write(ref lastUiRefresh,Environment.TickCount64);
                Interlocked.Exchange(ref refreshScheduled,0);
                results.Refresh();
            });
        }
        results=new Page("搜索结果",list=>{
            Result[] books;
            string[] errors;
            lock(syncLock) { books=liveBooks.ToArray(); errors=liveErrors.ToArray(); }
            var scoped=books.Where(b=>b.Matches(q,activeScope)).ToArray();
            var shown=scoped.Where(b=>(b.Source.Name+b.Author+b.Name).Contains(filter,StringComparison.OrdinalIgnoreCase)).ToArray();
            if(searching) {
                list.Header(string.IsNullOrEmpty(q)?"正在加载发现内容":$"正在搜索「{q}」");
                list.Add("正在搜索中",null,$"已完成 {Volatile.Read(ref finished)} / {sources.Length} 个书源，已找到 {shown.Length} 条",loading:true);
            } else {
                if(category==null && !string.IsNullOrEmpty(q)) {
                    list.Add("搜索范围",()=>list.Push(new Page("搜索范围",sp=>{
                        for(int i=0;i<ScopeLabels.Length;i++) {
                            int n=i;
                            sp.Add(ScopeLabels[n],()=>{activeScope=(SearchScope)n;sp.Back();},selected:n==(int)activeScope);
                        }
                    })),ScopeLabel(activeScope),symbol:"line.3.horizontal.decrease.circle",adjust:up=>{
                        int next=Math.Clamp((int)activeScope+(up?1:-1),0,ScopeLabels.Length-1);
                        if(next==(int)activeScope) return null;
                        activeScope=(SearchScope)next;
                        UI.Haptic();
                        list.BeginInvokeOnMainThread(list.Refresh);
                        return ScopeLabels[next];
                    },hint:"上下轻扫切换全部、按书名或按作者");
                }
                list.Add("筛选结果",()=>list.Input("筛选结果","按书源或作者筛选",filter,v=>{filter=v;list.Refresh();}),
                    filter==""?"按书源或作者筛选":filter,symbol:"magnifyingglass");
                if(errors.Length>0) list.Add($"{errors.Length} 个书源未完成",()=>list.Push(new Page("书源提示",r=>{
                    foreach(var e in errors) r.Add(e);
                })),"轻点查看失败原因",symbol:"exclamationmark.triangle");
                string scopeSuffix=activeScope==SearchScope.All?"":$"，范围：{ScopeLabel(activeScope)}";
                list.Header($"共 {shown.Length} 条结果{scopeSuffix}");
                if(shown.Length==0 && books.Length>0 && activeScope!=SearchScope.All)
                    list.Add("当前搜索范围下无匹配结果",()=>{activeScope=SearchScope.All;list.Refresh();},$"已有 {books.Length} 条总结果，轻点切换为「全部」查看",symbol:"arrow.counterclockwise");
            }
            foreach(var hit in shown) {
                string authorText=string.IsNullOrWhiteSpace(hit.Author)?"作者未知":hit.Author;
                string introText=string.IsNullOrWhiteSpace(hit.Intro)?"无":TrimIntro(hit.Intro);
                string desc=$"{authorText} · {hit.Source.Name}\n简介：{introText}";
                void AddDirect()=>list.Work("正在加入书架",async token=>{
                    var loaded=await Web.Details(hit,token);
                    token.ThrowIfCancellationRequested();
                    bool already=Db.Shelf().Any(e=>e.Id==loaded.Id);
                    await SaveToShelf(loaded,previous,token);
                    UI.Haptic();
                    UI.Say(already?$"《{loaded.Title}》已在书架中":$"已将《{loaded.Title}》加入书架");
                    list.Notice(already?"已在书架中":"已加入书架",$"《{loaded.Title}》，共 {loaded.Chapters.Length} 章。");
                });
                var options=new Page.Option[] {
                    new("加入书架",AddDirect),
                    new("查看详情",()=>list.Push(OnlineDetail(hit,previous)))
                };
                list.Add(hit.Name,()=>list.Push(OnlineDetail(hit,previous)),desc,options:options,symbol:"book.closed");
            }
        });
        p.Push(results);
        UIAccessibility.PostNotification(UIAccessibilityPostNotification.ScreenChanged,results.View);
        results.Work(string.IsNullOrEmpty(q)?"正在加载":$"正在搜索{q}",async ct=>{
            try {
                // Reject unsupported syntax before acquiring a network slot.
                var runnable=new List<Source>(sources.Length);
                foreach(var s in sources) {
                    if(category==null && Online.SearchError(s,q) is string preErr) {
                        lock(syncLock) liveErrors.Add(s.Name+"，"+preErr);
                        Interlocked.Increment(ref finished);
                    } else runnable.Add(s);
                }
                if(runnable.Count>0) {
                    const int maxConcurrency=16;
                    using var gate=new SemaphoreSlim(maxConcurrency);
                    using var budget=CancellationTokenSource.CreateLinkedTokenSource(ct);
                    budget.CancelAfter(TimeSpan.FromSeconds(25));
                    double perSourceSeconds=Math.Clamp(22.0/Math.Ceiling(runnable.Count/(double)maxConcurrency),5,10);
                    await Task.WhenAll(runnable.Select(async s=>{
                        try {
                            await gate.WaitAsync(budget.Token).ConfigureAwait(false);
                            try {
                                using var perSource=CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                                perSource.CancelAfter(TimeSpan.FromSeconds(perSourceSeconds));
                                var hits=await Web.Search(s,q,perSource.Token,category).ConfigureAwait(false);
                                if(hits.Length>0) {
                                    lock(syncLock) liveBooks.AddRange(hits);
                                    if(!ct.IsCancellationRequested) ScheduleRefresh();
                                }
                            } finally {
                                gate.Release();
                                int count=Interlocked.Increment(ref finished);
                                if(!ct.IsCancellationRequested && (count==sources.Length || count%3==0))
                                    ScheduleRefresh();
                            }
                        } catch(Exception ex) when(!ct.IsCancellationRequested) {
                            lock(syncLock) liveErrors.Add(s.Name+"，"+(ex is OperationCanceledException?"搜索超时":ex.Message));
                            ScheduleRefresh();
                        }
                    })).ConfigureAwait(false);
                }
                ct.ThrowIfCancellationRequested();
                searching=false;
                results.BeginInvokeOnMainThread(()=>{
                    results.Refresh();
                    if(ct.IsCancellationRequested || results.NavigationController?.TopViewController!=results ||
                       results.View?.Window==null) return;
                    int matched;
                    lock(syncLock) matched=liveBooks.Count(b=>b.Matches(q,activeScope));
                    UI.Say($"搜索完成，找到 {matched} 条结果");
                    if(UIAccessibility.IsVoiceOverRunning && results.HasRows) results.FocusFirst();
                });
            } catch(OperationCanceledException) {
                searching=false;
                results.BeginInvokeOnMainThread(results.Refresh);
                throw;
            }
        },streamingSearch:true);
    }
    static Page OnlineDetail(Result hit,Entry? previous)
    {
        Book? loaded=null;
        string? loadError=null;
        bool fetching=true;
        Page? detail=null;
        void LoadNow() {
            fetching=true;loadError=null;
            detail!.Refresh();
            detail.Work("正在加载书籍详情",async ct=>{
                try {
                    var b=await Web.Details(hit,ct);
                    ct.ThrowIfCancellationRequested();
                    loaded=b;fetching=false;
                    detail.Refresh();
                    UI.Say($"已载入《{b.Title}》，共 {b.Chapters.Length} 章");
                } catch(Exception ex) when(ex is not OperationCanceledException) {
                    loadError=ex.Message;fetching=false;
                    detail.Refresh();
                    UI.Say("详情加载失败，简介显示为无");
                } finally {
                    if(fetching) {fetching=false;detail.Refresh();}
                }
            });
        }
        detail=new Page("书籍详情",p=>{
            string title=loaded?.Title??hit.Name;
            string author=loaded?.Author is {Length:>0} a?a:hit.Author;
            string intro=loaded?.Intro is {Length:>0} i?i:hit.Intro;
            p.Header(title);
            p.Add("作者",null,string.IsNullOrWhiteSpace(author)?"无":author,symbol:"person");
            p.Add("简介",null,string.IsNullOrWhiteSpace(intro)?"无":intro,symbol:"text.alignleft");
            if(fetching) {
                p.Add("目录加载中",null,"正在从书源读取目录与简介，请稍候",loading:true);
            } else if(loaded!=null) {
                var book=loaded;
                p.Add("目录",()=>p.Push(Contents(book,(q,c,r)=>Read(q,book,c,r))),$"共 {book.Chapters.Length} 章，轻点查看并试读",symbol:"list.bullet");
            } else {
                p.Add("目录加载失败",LoadNow,(loadError??"未能获取目录")+"，轻点重试",symbol:"exclamationmark.triangle");
            }
            p.Add("来源",()=>SearchBox(p,title,previous,excludeSourceUrl:hit.Source.Url),
                $"{hit.Source.Name} · 轻点在其他来源中搜索此书",symbol:"arrow.triangle.2.circlepath");
            if(loaded!=null) {
                var book=loaded;
                bool inShelf=Db.Shelf().Any(e=>e.Id==book.Id);
                if(inShelf) {
                    p.Add("已在书架中 · 开始阅读",()=>p.Work("正在打开图书",async ct=>{
                        var saved=await Storage(db=>db.Open(book.Id,false),ct);
                        var entry=Db.Shelf().Single(x=>x.Id==book.Id);
                        int c=Math.Clamp(entry.At.Chapter,0,saved.Chapters.Length-1);
                        await EnsureChapter(saved,c,ct);
                        ct.ThrowIfCancellationRequested();
                        if(p.NavigationController?.TopViewController==p) p.Push(new Reader(saved,c,entry.At.Row));
                    }),"轻点直接开始阅读",symbol:"book.fill");
                } else {
                    p.Add("加入书架",()=>p.Work("正在加入书架",async ct=>{
                        await SaveToShelf(book,previous,ct);
                        UI.Haptic();
                        p.Refresh();
                        UI.Say($"已将《{book.Title}》加入书架");
                    }),$"共 {book.Chapters.Length} 章，加入后可在书架阅读",symbol:"plus.circle.fill");
                }
            }
        });
        detail.BeginInvokeOnMainThread(LoadNow);
        return detail;
    }
}

class Editor(Source? source) : UIViewController
{
    readonly UITextView input=new();
    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        Title="书源 JSON";
        View!.BackgroundColor=UIColor.SystemBackground;
        input.Text=source?.Json??"{\n  \"bookSourceName\": \"\",\n  \"bookSourceGroup\": \"\",\n  \"bookSourceUrl\": \"https://\"\n}";
        input.AccessibilityLabel="书源 JSON，bookSourceGroup 为分组";
        input.Font=UIFont.PreferredBody; input.AdjustsFontForContentSizeCategory=true;
        input.AutocorrectionType=UITextAutocorrectionType.No;
        input.SmartQuotesType=UITextSmartQuotesType.No;
        input.TranslatesAutoresizingMaskIntoConstraints=false;
        View.AddSubview(input);
        var safe=View.SafeAreaLayoutGuide;
        NSLayoutConstraint.ActivateConstraints([input.LeadingAnchor.ConstraintEqualTo(safe.LeadingAnchor),
            input.TrailingAnchor.ConstraintEqualTo(safe.TrailingAnchor),input.TopAnchor.ConstraintEqualTo(safe.TopAnchor),
            input.BottomAnchor.ConstraintEqualTo(View.KeyboardLayoutGuide.TopAnchor)]);
        NavigationItem.RightBarButtonItem=new UIBarButtonItem("保存",UIBarButtonItemStyle.Plain,(_,_)=>{
            try {
                var value=Source.Parse(input.Text??"").Single();
                if(source!=null && source.Url!=value.Url) throw new InvalidDataException("编辑时请保留原书源网址。如需更换请新建。");
                if(source==null && Db.Sources().Any(s=>s.Url==value.Url)) throw new InvalidDataException("此网址已存在，请在原书源中编辑。");
                Db.SaveSources([value]);
                NavigationController?.PopViewController(UI.Animate);
            } catch(Exception ex){this.Notice("书源格式有误",ex.Message);}
        });
    }
}