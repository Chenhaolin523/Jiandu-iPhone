using Foundation;
using AVFoundation;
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
    // Do not let managed exceptions unwind through the native coordination callback.
    static Book ReadDocument(NSUrl url,CancellationToken ct)
    {
        if(!url.IsFileUrl || url.Path is not string path ||
            Path.GetExtension(path).ToLowerInvariant() is not (".txt" or ".epub"))
            throw new InvalidDataException("请选择 TXT 或 EPUB 文件。");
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
                    result=Import.Read(file);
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
                var book=await ImportBook(()=>Import.Read(path),ct);
                ct.ThrowIfCancellationRequested();
                p.Refresh();
                UI.Say($"已导入{book.Title}，共{book.Chapters.Length}章");
            }),"TXT、EPUB",symbol:"square.and.arrow.down");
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
        p.Add(e.At.Modified==0?"开始阅读":"继续阅读",()=>Read(p,b,chapter,e.At.Row),b.Chapters[chapter].Title);
        p.Add("目录",()=>p.Push(Contents(b,(q,c,r)=>Read(q,b,c,r))),$"共 {e.Count} 章");
        p.Add("书签",()=>p.Push(Marks(b,(q,c,r)=>Read(q,b,c,r))),$"{Db.Marks(id).Count} 个");
        p.Add("更改分组",()=>p.Input("分组名称","清空即可取消分组",e.Group,g=>{ Db.Group(id,g);p.Refresh(); }),e.Group);
        if (b.Source!="") {
            p.Add("检查目录更新",()=>p.Work("正在更新目录",async ct=>{
                var src=Db.Sources().SingleOrDefault(s=>s.Url==b.Source) ?? throw new InvalidDataException("请重新导入对应书源。");
                var fresh=await Web.Details(new Result(src,b.Title,b.Author,b.Url),ct);
                if (fresh.Chapters.Length < b.Chapters.Length || b.Chapters.Where((c,i)=>fresh.Chapters[i].Url!=c.Url).Any())
                    throw new InvalidDataException("目录发生重排，已保留本地版本，避免进度错位。");
                b.Chapters.CopyTo(fresh.Chapters,0);
                int added=fresh.Chapters.Length-b.Chapters.Length;
                await Storage(db=>{db.Save(fresh);return true;},ct);
                b=fresh;p.Refresh();UI.Say($"新增{added}章");
            }));
            p.Add("切换书源",()=>SearchBox(p,b.Title,e),"查找其他版本，原书仍会保留");
        }
        p.Add("阅读时长",null,Duration(e.Seconds));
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
    public static readonly float[] Speeds=[.30f,.37f,.43f,AVSpeechUtterance.DefaultSpeechRate,.56f,.62f,.71f,.80f,.90f,AVSpeechUtterance.MaximumSpeechRate];
    static int SpeedIndex=>Prefs.IntForKey("speechPercent") is >0 and var value?
        Math.Clamp((int)value/10-1,0,9):new[]{3,2,4,4,5}[Option("speed",5)];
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
            for(int i=0;i<Speeds.Length;i++) {
                int value=(i+1)*10;
                q.Add(value+"%",()=>{Prefs.SetInt(value,"speechPercent");q.Back();},
                    i==3?"系统默认":i==5?"原版最快":i==9?"系统上限":null,selected:i==SpeedIndex);
            }
        })),(SpeedIndex+1)*10+"%");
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
    public static Page Sources()=>new("书源管理",p=>{
        p.Add("从链接导入书源",()=>Link(p),"HTTPS 书源 JSON 直链",symbol:"link");
        p.Add("导入书源",()=>p.Pick(false,async (file,ct)=>{
            PreviewSources(p,await Task.Run(()=>SourcePackage.Read(file),ct),ct);
        },sources:true),"支持阅读 JSON 或备份 ZIP。请只导入可信且获授权的书源。",symbol:"doc.badge.plus");
        p.Add("新建书源",()=>p.Push(new Editor(null)),symbol:"plus.circle");
        var all=Db.Sources();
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
            foreach(var source in g) p.Add(source.Name,()=>p.Push(new Page(source.Name,q=>{
                var s=Db.Sources().Single(x=>x.Url==source.Url);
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
            })),source.Report);
        }
    });

    public static Page Discover()=>new("发现",p=>{
        p.Add("多书源搜索",()=>SearchBox(p),symbol:"magnifyingglass");
        p.Add("从链接导入书源",()=>Link(p),symbol:"link");
        p.Add("管理书源",()=>p.Push(Sources()),symbol:"slider.horizontal.3");
        var sources=Db.Sources().Where(s=>s.Runnable).ToList();
        if (sources.Count==0) p.Add("暂无可用的文字书源，请在管理书源中查看原因。");
        foreach(var src in sources) {
            p.Header(src.Name);
            if(src.Rule("searchUrl")!="") p.Add("在此书源搜索",()=>SearchBox(p,only:src),src.Name);
            foreach(var option in src.Categories())
                p.Add(option.Name,()=>Find(p,[src],"",option.Url,null));
        }
    });
    static void SearchBox(Page p,string term="",Entry? previous=null,Source? only=null)
    {
        Source[] all=only==null ? Db.Sources().ToArray():[only];
        var sources=all.Where(s=>s.Runnable && s.Rule("searchUrl")!="").ToArray();
        if(sources.Length==0) {
            p.Ask("暂无可搜索的书源",all.Length==0?"请先导入书源。":"请检查启用状态、HTTPS 地址和搜索规则。","从链接导入",()=>Link(p));return;
        }
        p.Input(only?.Name??"多书源搜索",$"联网搜索 {sources.Length} 个书源，跳过 {all.Length-sources.Length} 个已停用或规则不兼容的书源",term,q=>{
            if(q!="") Find(p,sources,q,null,previous);
        });
    }
    static void Find(Page p,Source[] sources,string q,string? category,Entry? previous)
    {
        p.Work("正在查找图书",async ct=>{
            using var gate=new SemaphoreSlim(6);
            using var budget=CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(75));
            var responses=await Task.WhenAll(sources.Select(async s=>{
                try {
                    await gate.WaitAsync(budget.Token);
                    try {
                        using var perSource=CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                        perSource.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(70/Math.Ceiling(sources.Length/6.0),4,20)));
                        return (Hits:await Web.Search(s,q,perSource.Token,category),Error:"");
                    }
                    finally {gate.Release();}
                } catch(Exception ex) when(!ct.IsCancellationRequested) {
                    return (Hits:Array.Empty<Result>(),Error:s.Name+"，"+(ex is OperationCanceledException?"搜索超时":ex.Message));
                }
            }));
            ct.ThrowIfCancellationRequested();
            var books=responses.SelectMany(x=>x.Hits).ToArray();
            var errors=responses.Where(x=>x.Error!="").ToArray();
            string filter="";
            p.Push(new Page("搜索结果",list=>{
                list.Add("筛选结果",()=>list.Input("筛选结果","按书源或作者筛选",filter,v=>{filter=v;list.Refresh();}),filter);
                if(errors.Length>0) list.Add($"{errors.Length} 个书源未完成",()=>list.Push(new Page("书源提示",r=>{
                    foreach(var e in errors) r.Add(e.Error);
                })));
                var shown=books.Where(b=>(b.Source.Name+b.Author).Contains(filter,StringComparison.OrdinalIgnoreCase)).ToArray();
                list.Header($"共 {shown.Length} 条结果");
                foreach(var hit in shown) list.Add(hit.Name,()=>list.Work("正在载入目录",async token=>{
                    var book=await Web.Details(hit,token);
                    token.ThrowIfCancellationRequested();
                    list.Ask("加入书架？",$"{book.Title}，共 {book.Chapters.Length} 章。"+(previous==null?"":"新版本会独立保存，按章名尝试定位。"),"加入",()=>list.Work("正在加入书架",async ct=>{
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
                        var saved=existing?await Storage(db=>db.Open(book.Id,false),ct):book;
                        ct.ThrowIfCancellationRequested();
                        if(list.NavigationController?.TopViewController==list) list.Push(Detail(saved));
                    }));
                }),hit.Author+"，"+hit.Source.Name);
            }));
        });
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