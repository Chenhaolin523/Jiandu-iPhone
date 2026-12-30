using Foundation;
using AVFoundation;
using PdfKit;
using UIKit;
using ReadBox;
using static State;

static class Screens
{
    static Task<T> Storage<T>(Func<Library,T> run,CancellationToken token)=>Task.Run(()=>{
        using var db=new Library(State.DatabasePath,prepared:true);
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
        var texts=new List<string>();
        long total=0;
        nint pages=(nint)doc.PageCount;
        for(nint i=0;i<pages;i++) {
            ct.ThrowIfCancellationRequested();
            using var page=doc.GetPage(i);
            var text=page?.Text;
            if(string.IsNullOrWhiteSpace(text)) continue;
            if((total+=text.Length)>20*1024*1024) throw new InvalidDataException("PDF 提取的文字过多，请分册导入。");
            texts.Add(text);
        }
        if(texts.Count==0) throw new InvalidDataException("此 PDF 未包含可提取文字（可能是扫描版）。");
        string name=Path.GetFileNameWithoutExtension(path);
        string? Attr(string key)=>(doc.DocumentAttributes?[new NSString(key)] as NSString)?.ToString().Trim();
        string title=Attr("Title") is {Length:>0} t?t:name;
        string author=Attr("Author")??"";
        return Import.Txt(id,title,Import.JoinPages(texts)) with {Author=author};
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
        BookArt.Forget(book.Id);
        return book;
    }
    // Shared by the file picker and by documents opened from other apps. It keeps going when the page changes.
    internal static void ImportMany(Page shelf,NSUrl[] urls,Action<string,string> finished)=>
        shelf.Work(urls.Length==1?"正在导入书籍":$"正在导入 {urls.Length} 本书",async ct=>{
            // Do not retain the full text of every successfully imported book until the batch ends.
            int imported=0;
            string single="";
            var failures=new List<string>();
            try {
                foreach(var url in urls) {
                    ct.ThrowIfCancellationRequested();
                    try {
                        var book=await ImportDocument(url,ct);
                        if(++imported==1) single=$"已导入《{book.Title}》，共 {book.Chapters.Length} 章";
                    } catch(Exception ex) when(ex is not OperationCanceledException) {
                        failures.Add($"{url.LastPathComponent}，{ex.Message}");
                    }
                }
            } finally {
                // Cancelling a batch leaves the books already committed to SQLite on the shelf.
                if(imported>0 && shelf.IsViewLoaded) shelf.Refresh();
            }
            if(imported>0) UI.SuccessHaptic();
            string summary=imported==1 && failures.Count==0 ? single
                : $"已导入 {imported} 本书"+(failures.Count==0?"":$"，{failures.Count} 本失败");
            finished(summary,string.Join("\n",failures));
        },timeoutSeconds:Math.Max(90,urls.Length*60),keepRunning:true);
    static void OpenDetail(Page page,string id)=>page.Work("正在读取目录",async ct=>{
        var book=await Storage(db=>db.Open(id,false),ct);
        ct.ThrowIfCancellationRequested();
        if(page.NavigationController?.TopViewController==page) page.Push(Detail(book));
    });
    internal static void RemoveBook(string id)
    {
        if(AudioPlayer.Shared.IsBook(id)) AudioPlayer.Shared.Stop(clearBook:true);
        Db.Delete(id);
        BookArt.Forget(id);
        UI.SuccessHaptic();
        UI.Report("已从书架移除");
    }
    internal static void ConfirmRemoveBook(UIViewController owner,string id,string title,Action afterRemove)
    {
        owner.Ask($"移除《{title}》？","将删除本机正文、进度和书签，原文件不受影响。","移除",()=>{
            RemoveBook(id);
            afterRemove();
        },destructive:true);
    }
    static string Progress(Entry e,string separator)
    {
        if(e.At.Modified==0 && e.LastOpened==0) return $"未读{separator}共 {e.Count} 章";
        int chapter=Math.Min(e.Count,e.At.Chapter+1);
        int percent=e.Count>0?Math.Clamp((int)Math.Round(chapter*100.0/e.Count),1,100):0;
        return $"第 {chapter} 章，共 {e.Count} 章{separator}{percent}%";
    }
    static string Joined(string separator,params string[] parts)=>string.Join(separator,parts.Where(x=>x!=""));
    // VoiceOver reads the title, author and progress. Group and reading time wait in the More Content rotor.
    internal static ListRow BookRow(Entry e,Action open,Page.Option[] options)
    {
        string time=e.Seconds<60?"":Duration(e.Seconds);
        var extra=new List<(string,string)>();
        if(e.Group!="") extra.Add(("分组",e.Group));
        if(time!="") extra.Add(("阅读时长",time));
        return new(e.Title,Joined(" · ",e.Author,Progress(e," · "),e.Group,time==""?"":"已读 "+time),open) {
            Spoken=Joined("，",e.Author,Progress(e,"，")),
            Extra=extra.ToArray(),Options=options,CoverKey=e.Id,CoverData=()=>Db.Cover(e.Id)
        };
    }
    internal static Page.Option[] BookOptions(UIViewController owner,Entry e,Action<string> open,Action refresh)
    {
        var options=new List<Page.Option> {
            new("图书详情",()=>open("详情"),Symbol:"info.circle"),
            new("目录",()=>open("目录"),Symbol:"list.bullet"),
            new("书签",()=>open("书签"),Symbol:"bookmark"),
            new("更改分组",()=>owner.Input("分组名称","清空即可取消分组",e.Group,g=>{Db.Group(e.Id,g);refresh();}),Symbol:"folder")
        };
        if(e.Source!="") options.Add(new("切换书源",()=>SearchBox(owner,e.Title,e),Symbol:"arrow.triangle.2.circlepath"));
        options.Add(new("从书架移除",()=>ConfirmRemoveBook(owner,e.Id,e.Title,refresh),true,"trash"));
        return options.ToArray();
    }
    internal static async Task<UIViewController> BookScreen(Entry e,string target,CancellationToken ct)
    {
        var b=await Storage(db=>db.Open(e.Id,false),ct);
        var latest=Db.ShelfPosition(e.Id) ?? e.At;
        int c=Math.Clamp(latest.Chapter,0,b.Chapters.Length-1);
        if(target=="阅读") await EnsureChapter(b,c,ct);
        ct.ThrowIfCancellationRequested();
        void Choose(Page q,int section,int r)=>Read(q,b,section,r);
        return target switch {
            "目录"=>Contents(b,Choose,c),"书签"=>Marks(b,Choose),
            "详情"=>Detail(b),_=>new Reader(b,c,latest.Row)
        };
    }
    public static Page Shelf()
    {
        string group="";
        Page shelf=null!;
        void AddBooks()=>shelf.PickBooks(urls=>ImportMany(shelf,urls,(summary,detail)=>{
            if(detail=="") UI.Report(summary);
            else shelf.Notice(summary,detail);
        }));
        void Open(Entry e,string target)=>shelf.Work("正在打开图书",async ct=>{
            var screen=await BookScreen(e,target,ct);
            if(shelf.NavigationController?.TopViewController==shelf) shelf.Push(screen);
        });
        shelf=new Page("书架",p=> {
            if(p.ImportResult is {} last) p.Add("外部导入结果",()=>p.Ask(last.Summary,last.Detail,"知道了",()=>{
                p.ImportResult=null;p.Refresh();
            }),last.Summary,symbol:"tray.and.arrow.down");
            var all=Db.Shelf();
            if(all.Count==0) {
                p.Header("我的书籍");
                p.Add("书架还是空的",null,"可以导入本地书籍，也可以在「发现」中搜索并加入。",symbol:"books.vertical");
                p.Add("导入本地书籍",AddBooks,"TXT、EPUB、MOBI、AZW3、PDF、DOCX 等，可一次选择多本",symbol:"square.and.arrow.down");
                return;
            }
            // The shelf is sorted by recency, so the first opened book is the one to continue.
            if(group=="" && all.Count>1 && all.Find(x=>x.LastOpened>0 || x.At.Modified>0) is {} recent) {
                p.Header("继续阅读");
                p.Add(new ListRow(recent.Title,Progress(recent," · "),()=>Open(recent,"阅读")) {
                    Spoken=Progress(recent,"，"),CoverKey=recent.Id,CoverData=()=>Db.Cover(recent.Id)
                });
            }
            var groups=all.Select(x=>x.Group).Where(x=>x!="").Distinct().ToList();
            var entries=all.Where(x=>group==""||x.Group==group).ToArray();
            p.Header($"我的书籍，{entries.Length} 本");
            if (groups.Count>0 || group!="") p.Add("选择分组",()=>p.Push(new Page("分组",q=> {
                foreach(var g in groups.Prepend("")) q.Add(g==""?"所有分组":g,()=>{group=g;q.Back();},selected:g==group);
            })),group==""?"所有分组":group,symbol:"folder");
            foreach (var e in entries)
                p.Add(BookRow(e,()=>Open(e,"阅读"),BookOptions(p,e,target=>Open(e,target),p.Refresh)));
        });
        // Books come first. The two shelf-wide commands sit in the navigation bar.
        shelf.NavigationItem.RightBarButtonItems=[
            new UIBarButtonItem(UIBarButtonSystemItem.Add,(_,_)=>AddBooks()) {
                AccessibilityLabel="导入本地书籍",AccessibilityIdentifier="shelf.import"
            },
            new UIBarButtonItem(UIBarButtonSystemItem.Search,(_,_)=>shelf.Push(new ShelfSearchPage(shelf.Refresh))) {
                AccessibilityLabel="搜索书架",AccessibilityIdentifier="shelf.search"
            }
        ];
        return shelf;
    }

    internal static Page Detail(Book b) => new("图书详情",p=> {
        string id=b.Id;
        var e=Db.FindEntry(id) ?? throw new InvalidDataException("此书已从书架移除。");
        int chapter=Math.Clamp(e.At.Chapter,0,b.Chapters.Length-1);
        bool unread=e.At.Modified==0 && e.LastOpened==0;
        p.Header(b.Title);
        if(!string.IsNullOrWhiteSpace(b.Author)) p.Add("作者",null,b.Author,symbol:"person");
        p.Add("简介",null,string.IsNullOrWhiteSpace(b.Intro)?"无":b.Intro,symbol:"text.alignleft");
        p.Add(unread?"开始阅读":"继续阅读",()=>{
            var latest=Db.ShelfPosition(id) ?? e.At;
            int c=Math.Clamp(latest.Chapter,0,b.Chapters.Length-1);
            Read(p,b,c,latest.Row,explicitLocation:false);
        },b.Chapters[chapter].Title,symbol:"book.fill");
        p.Add("目录",()=>p.Push(Contents(b,(q,c,r)=>Read(q,b,c,r),chapter)),$"共 {e.Count} 章",symbol:"list.bullet");
        p.Add("书签",()=>p.Push(Marks(b,(q,c,r)=>Read(q,b,c,r))),$"{Db.Marks(id).Count} 个",symbol:"bookmark");
        p.Add("更改分组",()=>p.Input("分组名称","清空即可取消分组",e.Group,g=>{ Db.Group(id,g);p.Refresh(); }),e.Group==""?"未分组":e.Group,symbol:"folder");
        if (b.Source!="") {
            p.Add("检查目录更新",()=>p.Work("正在更新目录",async ct=>{
                var src=Db.FindSource(b.Source) ?? throw new InvalidDataException("请重新导入对应书源。");
                var fresh=await Web.Details(new Result(src,b.Title,b.Author,b.Url,b.Intro),ct);
                if (fresh.Chapters.Length < b.Chapters.Length || b.Chapters.Where((c,i)=>fresh.Chapters[i].Url!=c.Url).Any())
                    throw new InvalidDataException("目录发生重排，已保留本地版本，避免进度错位。");
                b.Chapters.CopyTo(fresh.Chapters,0);
                int added=fresh.Chapters.Length-b.Chapters.Length;
                await Storage(db=>{db.Save(fresh);return true;},ct);
                b=fresh;p.Refresh();UI.Report(added==0?"目录已是最新":$"新增 {added} 章");
            }),symbol:"arrow.clockwise");
            p.Add("切换书源",()=>SearchBox(p,b.Title,e,excludeSourceUrl:b.Source),"查找其他版本，原书仍会保留",symbol:"arrow.triangle.2.circlepath");
        }
        p.Add("阅读时长",null,Duration(e.Seconds),symbol:"clock");
        p.Add("从书架移除",()=>ConfirmRemoveBook(p,id,b.Title,p.Back),destructive:true);
    });
    internal static string Duration(long seconds) => seconds switch {
        <60=>"不到 1 分钟",
        <3600=>$"{seconds/60} 分钟",
        _=>$"{seconds/3600} 小时"+(seconds%3600>=60?$" {seconds%3600/60} 分钟":"")
    };
    internal static void Read(Page p,Book book,int c,int r,bool explicitLocation=true) => p.Work("正在打开章节",async ct=> {
        await EnsureChapter(book,c,ct);
        ct.ThrowIfCancellationRequested();
        if(p.NavigationController?.TopViewController!=p) return;
        if(explicitLocation) AudioPlayer.Shared.SelectLocation(book,c,r);
        p.Push(new Reader(book,c,r));
    });
    public static async Task EnsureChapter(Book b,int c,CancellationToken ct)
    {
        if (b.Chapters[c].Paragraphs.Length!=0) return;
        var cached=await Storage(db=>db.ReadChapter(b.Id,c,b.Chapters[c].Url),ct);
        ct.ThrowIfCancellationRequested();
        if(cached!=null) { b.Chapters[c]=b.Chapters[c] with {Paragraphs=cached};return; }
        if(b.Source=="") throw new InvalidDataException("本地章节缺失，请重新导入此书。");
        var source=Db.FindSource(b.Source) ?? throw new InvalidDataException("请先恢复对应书源。");
        var loaded=await Web.Load(source,b.Chapters[c],ct);
        ct.ThrowIfCancellationRequested();
        await Storage(db=>{db.SaveChapter(b.Id,c,loaded);return true;},ct);
        b.Chapters[c]=loaded;
    }
    public static Page Contents(Book b,Action<Page,int,int> choose,int currentChapter=-1)
    {
        if(AudioPlayer.Shared.IsBook(b.Id) && AudioPlayer.Shared.Speaking)
            currentChapter=AudioPlayer.Shared.Chapter;
        else if(currentChapter<0)
            currentChapter=Db.ShelfPosition(b.Id)?.Chapter??-1;
        string filter="";
        var page=new Page("目录",p=>{
            bool searchable=b.Chapters.Length>20;
            if(searchable) p.Add("搜索目录",()=>p.Input("搜索目录","按章节名称筛选，清空即可显示全部",filter,text=>{
                filter=text;
                p.Refresh();
                UI.Report(filter==""?"已显示全部章节":$"找到 {b.Chapters.Count(c=>Shown(c.Title))} 章");
            }),filter==""?null:$"正在筛选「{filter}」",symbol:"magnifyingglass");
            if(searchable) p.Header($"共 {b.Chapters.Length} 章");
            bool any=false;
            for(int i=0;i<b.Chapters.Length;i++){
                int c=i;
                if(!Shown(b.Chapters[c].Title)) continue;
                any=true;
                p.Add(b.Chapters[c].Title,()=>choose(p,c,0),selected:c==currentChapter);
            }
            if(!any) p.Add("没有匹配的章节");
        });
        bool Shown(string title)=>filter=="" || title.Contains(filter,StringComparison.OrdinalIgnoreCase);
        if(currentChapter>=0 && currentChapter<b.Chapters.Length) page.FocusRowOnOpen(currentChapter,b.Chapters.Length>20?1:0);
        return page;
    }
    public static Page Marks(Book b,Action<Page,int,int> choose) => new("书签",p=>{
        var marks=Db.Marks(b.Id).Where(m=>m.Chapter<b.Chapters.Length).ToArray();
        foreach(var mark in marks)
            p.Add($"{b.Chapters[mark.Chapter].Title}，第 {mark.Row+1} 段",()=>choose(p,mark.Chapter,mark.Row),mark.Label,
                options:[new("删除书签",()=>{Db.Remove(b.Id,mark);p.Refresh();UI.Report("已删除书签");},true,"trash")]);
        if (marks.Length==0) p.Add("还没有书签",null,"阅读时轻点段落，或在「更多」中选择「添加当前书签」。",symbol:"bookmark");
    });

    static Page HistoryPage()=>new("阅读历史",q=>{
        var shelfMap=Db.Shelf().ToDictionary(e=>e.Id);
        var activeItems=shelfMap.Values.Where(e=>e.LastOpened>0)
            .Select(e=>(Opened:e.LastOpened,Entry:(Entry?)e,Removed:(HistoryItem?)null));
        var removedItems=Db.History().Where(h=>!shelfMap.ContainsKey(h.Id))
            .Select(h=>(Opened:h.LastOpened,Entry:(Entry?)null,Removed:(HistoryItem?)h));
        var merged=activeItems.Concat(removedItems).OrderByDescending(x=>x.Opened)
            .ThenBy(x=>x.Entry?.Id??x.Removed?.Id,StringComparer.Ordinal).ToArray();
        if(merged.Length==0) {
            q.Add("暂无阅读历史");
            return;
        }
        using var formatter=new NSDateFormatter {
            Locale=NSLocale.AutoUpdatingCurrentLocale,
            TimeZone=NSTimeZone.LocalTimeZone,
            DateStyle=NSDateFormatterStyle.Short,
            TimeStyle=NSDateFormatterStyle.Short
        };
        string OpenedTime(long ms) {
            using var date=NSDate.FromTimeIntervalSince1970(ms/1000.0);
            return formatter.ToString(date);
        }
        foreach(var item in merged) {
            if(item.Entry is {} entry) {
                q.Add(entry.Title,()=>OpenDetail(q,entry.Id),
                    OpenedTime(entry.LastOpened),bookKey:entry.Id);
            } else if(item.Removed is {} removed) {
                var h=removed;
                string time=h.LastOpened>0?OpenedTime(h.LastOpened)+" · ":"";
                string detail=$"{time}第 {h.At.Chapter+1} 章 · 已从书架移除，可恢复";
                void RestoreBook()=>q.Work($"正在恢复《{h.Title}》",async ct=>{
                    var src=Db.FindSource(h.Source);
                    if(src==null) {
                        q.Ask("原书源已移除",$"未能找到《{h.Title}》的原书源，是否在当前可用书源中重新搜索？","搜索此书",()=>SearchBox(q,h.Title));
                        return;
                    }
                    var loaded=await Web.Details(new Result(src,h.Title,h.Author,h.Url,h.Intro),ct);
                    ct.ThrowIfCancellationRequested();
                    await Storage(db=>{
                        db.RestoreHistory(loaded,h);
                        return true;
                    },ct);
                    if(q.NavigationController?.TopViewController!=q) return;
                    UI.SuccessHaptic();
                    q.RefreshRestoredBook(loaded.Id,loaded.Title);
                });
                var options=new Page.Option[] {
                    new("恢复到书架",RestoreBook,Symbol:"arrow.counterclockwise"),
                    new("删除此记录",()=>q.Ask($"删除《{h.Title}》的历史记录？","删除后将无法从阅读历史恢复此书。","删除",()=>{
                        Db.DeleteHistory(h.Id);
                        q.Refresh();
                        UI.SuccessHaptic();
                        UI.Report("已删除历史记录");
                    },true),true,"trash")
                };
                q.Add(h.Title,RestoreBook,detail,options:options,symbol:"arrow.counterclockwise.circle");
            }
        }
    },showsLocalTime:true);
    public static Page Settings()=>new("设置",p=>{
        p.Add("阅读与听书",()=>p.Push(Preferences()),symbol:"textformat.size");
        p.Add("书源管理",()=>p.Push(Sources()),symbol:"globe");
        p.Add("备份与恢复",()=>p.Push(Backups()),symbol:"externaldrive");
        p.Add("WebDAV 同步",()=>p.Push(Sync()),symbol:"arrow.triangle.2.circlepath");
        p.Add("阅读历史",()=>p.Push(HistoryPage()),symbol:"clock");
        p.Header("使用帮助");
        p.Add("阅读正文时，点按段落可添加书签或从本段朗读，也可以通过顶部目录和底部工具栏控制章节与朗读。");
        p.Add("阅读样式跟随系统字体和显示设置。应用朗读由你主动启动，锁屏或离开正文页后仍可继续，可通过底部迷你播放器控制朗读或返回正文。");
        p.Header("关于");
        p.Add("隐私说明",()=>p.Push(Privacy()),symbol:"hand.raised");
        p.Add("开源许可",()=>p.Push(Licenses()),symbol:"doc.text");
        string Info(string key)=>NSBundle.MainBundle.ObjectForInfoDictionary(key)?.ToString()??"";
        p.Add("版本",null,$"{Info("CFBundleShortVersionString")}（{Info("CFBundleVersion")}）",symbol:"info.circle");
    });
    static Page Privacy()=>new("隐私说明",p=>{
        p.Header("保存在本机");
        p.Add("书籍正文、封面、阅读进度、书签、阅读历史、搜索历史、书源和设置都保存在本机，不会上传给开发者。");
        p.Add("ReadBox 不含广告、统计或跟踪组件，也不需要注册账号。");
        p.Header("会联网的功能");
        p.Add("在线搜索和阅读",null,"搜索词和章节请求会直接发送到你导入并启用的书源网站，由对方按自己的政策处理。");
        p.Add("WebDAV 同步",null,"只在你手动同步时，把书籍标识、阅读位置、时间和书签摘录发送到你填写的服务器。应用专用密码默认不保存，选择记住时存入本机钥匙串。");
        p.Header("你的控制");
        p.Add("可以随时移除书籍、阅读历史、搜索历史和书源。导出的备份未加密，请自行妥善保存。");
    });
    static Page Licenses()=>new("开源许可",p=>{
        p.Header("使用的开源组件");
        p.Add("AngleSharp",null,"MIT 许可，github.com/AngleSharp/AngleSharp");
        p.Add("Microsoft.Data.Sqlite",null,"MIT 许可，github.com/dotnet/efcore");
        p.Add("SQLitePCLRaw",null,"Apache 2.0 许可，github.com/ericsink/SQLitePCL.raw");
        p.Add(".NET 与 .NET for iOS",null,"MIT 许可，github.com/dotnet");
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
    // Percentage of the system text size, so Dynamic Type still applies first.
    public const int MinFontScale=80,MaxFontScale=300;
    public static int FontScale {
        get {
            int raw=(int)Prefs.IntForKey("fontScale");
            if(raw>0) return Math.Clamp((int)Math.Round(raw/10.0)*10,MinFontScale,MaxFontScale);
            return new[]{100,120,130}[Option("font",3)];
        }
    }
    static readonly string[] LineSpacings=["标准","紧凑","宽松","更宽"];
    public static float LineSpacing=>new[]{1.48f,1.25f,1.75f,2f}[Option("lineSpacing",LineSpacings.Length)];
    // Only typefaces that this device has. Songti and Kaiti are optional system downloads.
    static readonly (string Label,string Key)[] Typefaces=[("系统字体",""),("系统字体，加粗","bold"),("宋体","Songti SC"),("楷体","Kaiti SC")];
    static string? FaceName(string family)=>UIFont.FontNamesForFamilyName(family) is {Length:>0} names
        ? names.FirstOrDefault(x=>x.Contains("Regular")) ?? names[0] : null;
    public static UIFont ReadingFont()
    {
        var body=UI.BodyFont;
        // Beyond this a line holds only a few characters.
        nfloat size=(nfloat)Math.Min((double)body.PointSize*FontScale/100,Math.Max(120,(double)body.PointSize));
        string key=Prefs.StringForKey("typeface")??"";
        if(key!="" && key!="bold" && FaceName(key) is {} face && UIFont.FromName(face,size) is {} chosen) return chosen;
        var descriptor=key=="bold"?body.FontDescriptor.CreateWithTraits(UIFontDescriptorSymbolicTraits.Bold):null;
        return UIFont.FromDescriptor(descriptor??body.FontDescriptor,size) ?? body;
    }
    static int SpeedIndex=>Math.Clamp(SpeechPercent/5-1,0,Speeds.Length-1);
    public static float Rate=>Speeds[SpeedIndex];
    public static Page Preferences()=>new("阅读与听书",p=> {
        void MenuChoice(string label,string key,string[] options) {
            int current=Option(key,options.Length);
            p.Menu(label,options,current,idx=>{
                Prefs.SetInt(idx,key);
                UI.Haptic();
            });
        }
        void Scale(int value) {Prefs.SetInt(value,"fontScale");UI.Haptic();}
        p.Header("正文");
        p.Add("正文字号",()=>p.Push(new Page("正文字号",q=>{
            for(int v=MinFontScale;v<=MaxFontScale;v+=10) {
                int value=v;
                q.Add(value+"%",()=>{Scale(value);q.Back();},value==100?"跟随系统字号":null,selected:value==FontScale);
            }
        }).FocusRowOnOpen((FontScale-MinFontScale)/10)),FontScale+"%",adjust:up=>{
            int next=Math.Clamp(FontScale+(up?10:-10),MinFontScale,MaxFontScale);
            if(next==FontScale) return null;
            Scale(next);
            return next+"%";
        },hint:"相对系统字号，每次调整 10%",symbol:"textformat.size");
        var faces=Typefaces.Where(x=>x.Key is "" or "bold" || FaceName(x.Key)!=null).ToArray();
        p.Menu("正文字体",faces.Select(x=>x.Label).ToArray(),
            Math.Max(0,Array.FindIndex(faces,x=>x.Key==(Prefs.StringForKey("typeface")??""))),
            index=>{Prefs.SetString(faces[index].Key,"typeface");UI.Haptic();});
        MenuChoice("行距","lineSpacing",LineSpacings);
        MenuChoice("阅读背景","paper",["跟随系统","浅色","深色","暖色纸张"]);
        MenuChoice("阅读方式","mode",["连续滚动","按屏滚动，保留上下文"]);
        MenuChoice("旁白本章书签转子","bookmarkRotor",["关闭","开启"]);
        p.Header("听书");
        p.Add("朗读速度",()=>p.Push(new Page("朗读速度",q=>{
            for(int v=5;v<=100;v+=5) {
                int value=v;
                q.Add(value+"%",()=>{Prefs.SetInt(value,"speechPercent");AudioPlayer.Shared.ApplySpeechSettings();q.Back();},
                    value==40?"系统默认":value==60?"原版最快":value==100?"系统上限":null,selected:value==SpeechPercent);
            }
        })),SpeechPercent+"%",adjust:up=>{
            int next=Math.Clamp(SpeechPercent+(up?5:-5),5,100);
            if(next==SpeechPercent) return null;
            Prefs.SetInt(next,"speechPercent");
            AudioPlayer.Shared.ApplySpeechSettings();
            UI.Haptic();
            return next+"%";
        },hint:"每次调整 5%，正在朗读时立即生效");
        var voices=AVSpeechSynthesisVoice.GetSpeechVoices()
            .Where(v=>v.Language.StartsWith("zh",StringComparison.OrdinalIgnoreCase) || v.Language.StartsWith("yue"))
            .OrderBy(v=>v.Language).ThenBy(v=>v.Name).ToArray();
        var selected=voices.FirstOrDefault(v=>v.Identifier==Prefs.StringForKey("voice"));
        string Label(AVSpeechSynthesisVoice voice)=>voice.Name+"，"+voice.Language+
            ((int)voice.Quality switch {2=>"，增强版",3=>"，优质版",_=>""});
        p.Add("朗读声音",()=>p.Push(new Page("朗读声音",q=>{
            q.Add("系统默认普通话",()=>{Prefs.RemoveObject("voice");AudioPlayer.Shared.ApplySpeechSettings();q.Back();},selected:selected==null);
            foreach(var v in voices) q.Add(Label(v),()=>{Prefs.SetString(v.Identifier,"voice");AudioPlayer.Shared.ApplySpeechSettings();q.Back();},selected:v==selected);
        })),selected==null?"系统默认普通话":Label(selected));
        var player=AudioPlayer.Shared;
        p.Add("定时停止",()=>p.Push(new Page("定时停止",q=>{
            foreach(int minutes in Minutes) {
                int value=minutes;
                q.Add(value==0?"关闭":$"{value} 分钟",()=>{player.SetSleep(value);UI.Haptic();q.Back();},selected:value==player.SleepMinutes);
            }
            q.Add("正在朗读时立即开始计时，否则从下次朗读开始。到时停止一次，之后自动关闭。");
        })),player.SleepLabel);
    });

    static Page Backups()=>new("备份与恢复",p=>{
        p.Add("导出书架备份",()=>p.Work("正在整理书架",async ct=>{
            if(Db.Shelf().Count==0) throw new InvalidDataException("书架为空。");
            var file=Path.Combine(Path.GetTempPath(),$"ReadBox-{Guid.NewGuid():N}.zip");
            try {
                var dbPath=State.DatabasePath;
                await Task.Run(()=>{using var copy=new Library(dbPath,prepared:true); Backup.Write(copy,file);},ct);
                ct.ThrowIfCancellationRequested();
                var picker=new UIDocumentPickerViewController([NSUrl.FromFilename(file)],true);
                picker.DidPickDocumentAtUrls+=(_,_)=>{File.Delete(file);UI.Report("备份已导出");};
                picker.WasCancelled+=(_,_)=>File.Delete(file);
                p.PresentViewController(picker,UI.Animate,null);
            } catch { File.Delete(file);throw; }
        }),"包含本地正文、已缓存章节、分组、进度和书签。文件未加密，请保存在私人目录。");
        p.Add("从 ReadBox ZIP 恢复",()=>p.Pick(async (file,ct)=>{
            var items=await Task.Run(()=>Backup.Read(file),ct);
            ct.ThrowIfCancellationRequested();
            p.Ask("恢复书架？",$"备份中有 {items.Count} 本书。已有书籍会跳过。","恢复",()=>p.Work("正在恢复书架",async token=>{
                int count=await Storage(db=>db.Restore(items),token);
                p.Notice("恢复完成",$"已恢复 {count} 本书");
            },keepRunning:true));
        },backup:true),"仅导入自己创建的备份。需要另行导入在线书源。");
    });

    static Page Sync()=>new("WebDAV 同步",p=>{
        string folder=Prefs.StringForKey("folder")??"",account=Prefs.StringForKey("account")??"";
        p.Add("服务器目录",()=>p.Input("服务器目录","已存在的 HTTPS 文件夹",folder,v=>{
            Transport.Https(v); Prefs.SetString(v,"folder");p.Refresh();
        }),folder);
        p.Add("用户名",()=>p.Input("用户名","输入 WebDAV 用户名",account,v=>{Prefs.SetString(v,"account");p.Refresh();}),account);
        string slot=Vault.Slot(folder,account);
        bool remember=Prefs.BoolForKey("davRemember");
        void Merge(string secret,bool stored=false)=>p.Work("正在合并进度",async ct=>{
            var dav=new Dav(Http);
            Snapshot merged;
            try {
                merged=await dav.Sync(Db.Export(),folder,account,secret,ct);
            } catch(HttpRequestException ex) when(ex.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden) {
                if(stored && !Vault.Remove(slot))
                    throw new InvalidDataException("服务器拒绝了登录，且未能删除已保存的密码。请解锁设备后重试。");
                p.Refresh();
                throw new InvalidDataException("服务器拒绝了用户名或密码，请重新输入。");
            }
            ct.ThrowIfCancellationRequested();
            Db.Apply(merged);
            string note="";
            if(remember && !stored) {
                if(Vault.Save(slot,secret)) p.Refresh();
                else note="\n未能把密码存入钥匙串，下次仍需输入。";
            }
            if(dav.DownloadOnly) p.Notice("仅合并到本机","服务器没有提供强 ETag。为防止覆盖其他设备的进度，本次未上传。"+note);
            else p.Notice("同步完成","已合并相同书籍的进度和书签。"+note);
        });
        void AskPassword()=>p.Input("应用专用密码",remember?"同步成功后存入本机钥匙串。":"只用于本次同步，不保存密码。","",secret=>{
            if(secret!="") Merge(secret);
        },true);
        p.Add("合并进度与书签",()=> {
            if (folder==""||account=="") {p.Notice("请先设置服务器目录和用户名");return;}
            if(remember && Vault.Read(slot) is {} known) Merge(known,stored:true);
            else AskPassword();
        });
        p.Add("记住密码",()=>{
            if(remember && !Vault.Remove(slot)) {
                p.Notice("未能删除已保存的密码","请解锁设备后重试。「记住密码」仍然开启。");
                return;
            }
            Prefs.SetBool(!remember,"davRemember");
            p.Refresh();
            UI.Say(remember?"已关闭":"已开启");
        },remember?"已开启，密码保存在本机钥匙串":"已关闭，每次同步时输入",selected:remember);
        if(remember && Vault.Read(slot)!=null) p.Add("删除已保存的密码",()=>{
            if(!Vault.Remove(slot)) { p.Notice("未能删除已保存的密码","请解锁设备后重试。");return; }
            p.Refresh();
            UI.Report("已删除保存的密码");
        },destructive:true);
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
                    Db.SaveSources(items);q.Back();UI.Report($"已保存 {items.Length} 个书源");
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
    static async void CheckAllSources(Page p)
    {
        var all=Db.Sources();
        if(all.Count==0) { p.Notice("暂无书源","请先导入或新建书源。"); return; }
        if(p.PresentedViewController!=null) return;
        using var cts=new CancellationTokenSource(TimeSpan.FromSeconds(300));
        var sheet=new SourceCheckSheet(all.Count,cts);
        await p.PresentViewControllerAsync(sheet,UI.Animate);
        UI.Say($"正在检查 {all.Count} 个书源");
        long lastUi=0;
        SourceCheck[]? results=null;
        Exception? failure=null;
        try {
            results=await Web.CheckAll(all,cts.Token,(done,total)=>{
                long now=Environment.TickCount64;
                if(done==total || now-Volatile.Read(ref lastUi)>=120) {
                    Volatile.Write(ref lastUi,now);
                    sheet.BeginInvokeOnMainThread(()=>sheet.Update(done,total));
                }
            });
        } catch(OperationCanceledException) {}
        catch(Exception ex) { failure=ex; }

        async Task DismissSheet() {
            if(sheet.PresentingViewController!=null) await sheet.DismissViewControllerAsync(UI.Animate);
        }
        await DismissSheet();
        if(cts.IsCancellationRequested) { UI.Report(sheet.Cancelled?"已取消检查":"检查超时，请重试"); return; }
        if(failure!=null) { p.Notice("检查未完成",failure.Message); return; }
        if(results==null || !p.IsViewLoaded || p.View?.Window==null || p.PresentedViewController!=null) return;

        var invalid=results.Where(x=>x.Status==SourceStatus.Invalid).ToArray();
        var review=results.Where(x=>x.Status==SourceStatus.Review).ToArray();
        int reachable=results.Count(x=>x.Status==SourceStatus.Reachable);
        int skipped=results.Count(x=>x.Status==SourceStatus.Disabled);
        string summary=$"共 {all.Count} 个书源：入口可访问 {reachable} 个，无效 {invalid.Length} 个，待复查 {review.Length} 个，停用跳过 {skipped} 个。";
        if(invalid.Length>0) {
            summary+="\n仅清理确认无效的书源。具体原因见检查明细。";
        } else if(review.Length>0) {
            summary+="\n待复查书源已保留，可在检查明细中逐条处理。";
        } else {
            summary+="\n所有已启用书源均检测正常，无需清理。";
        }
        void ConfirmDeleteInvalid() {
            p.Ask($"清理全部 {invalid.Length} 个无效书源？",
                "范围包括缺少必要规则，或搜索入口和首页均返回 404 或 410 的书源。删除后无法加载对应书籍未缓存的章节。建议先导出备份。","清理无效源",()=>{
                    int count=Db.RemoveInvalidSources(invalid);
                    UI.SuccessHaptic();
                    p.Refresh();
                    UI.Report($"已清理 {count} 个无效书源");
                },true);
        }
        UI.SuccessHaptic();
        var alert=UIAlertController.Create("书源可用性检查结果",summary,UIAlertControllerStyle.Alert);
        var details=results.OrderBy(x=>x.Status==SourceStatus.Reachable).ToArray();
        alert.AddAction(UIAlertAction.Create("查看检查明细",UIAlertActionStyle.Default,_=>
            p.Push(new SourceCheckDetailPage(details,p.Refresh))));
        var cleanup=UIAlertAction.Create($"清理无效源（{invalid.Length} 个）",UIAlertActionStyle.Destructive,
            _=>p.BeginInvokeOnMainThread(ConfirmDeleteInvalid));
        cleanup.Enabled=invalid.Length>0;
        alert.AddAction(cleanup);
        alert.AddAction(UIAlertAction.Create("好",UIAlertActionStyle.Cancel,null));
        p.PresentViewController(alert,UI.Animate,null);
    }
    public static Page Sources()=>new("书源管理",p=>{
        p.Add("从链接导入书源",()=>Link(p),"HTTPS 书源 JSON 直链",symbol:"link");
        p.Add("导入书源",()=>p.Pick(async (file,ct)=>{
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
                    picker.DidPickDocumentAtUrls+=(_,_)=>{File.Delete(file);UI.Report("书源已导出");};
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
                        UI.Report(src.Enabled?$"已停用{src.Name}":$"已启用{src.Name}");
                    },Symbol:src.Enabled?"pause.circle":"play.circle"),
                    new("删除书源",()=>p.Ask($"删除书源「{src.Name}」？","尚未缓存的章节将无法加载。","删除",()=>{
                        Db.RemoveSource(src.Url);
                        p.Refresh();
                        UI.SuccessHaptic();
                        UI.Report($"已删除{src.Name}");
                    },true),true,"trash")
                };
                p.Add(src.Name,()=>p.Push(new Page(src.Name,q=>{
                    var s=Db.FindSource(src.Url) ?? throw new InvalidDataException("此书源已删除。");
                    q.Header(s.Report);
                    q.Add("书源网址",null,s.Url);
                    q.Add(s.Enabled?"停用书源":"启用书源",()=>{Db.SaveSources([s.Toggle()]);q.Refresh();UI.Report(s.Enabled?"已停用":"已启用");});
                    q.Add("编辑 JSON 和分组",()=>q.Push(new Editor(s)));
                    if(s.Runnable) {
                        if(s.Rule("searchUrl")!="") q.Add("验证搜索规则",()=>SearchBox(q,only:s));
                        q.Add("检测首页连接",()=>q.Work("正在检测",async ct=>{
                            await Web.Test(s,ct);q.Notice("首页可访问","搜索、目录和正文规则需另行验证。");
                        }));
                    }
                    q.Add("移除书源",()=>q.Ask("移除书源？","尚未缓存的章节将无法加载。","移除",()=>{
                        Db.RemoveSource(s.Url);
                        UI.SuccessHaptic();
                        UI.Report($"已删除{s.Name}");
                        q.Back();
                    },true));
                })),src.Report,options:options);
            }
        }
    });

    internal static readonly string[] ScopeLabels=["全部","按书名","按作者"];
    static SearchScope CurrentScope=>(SearchScope)Option("searchScope",ScopeLabels.Length);
    internal static string ScopeLabel(SearchScope scope)=>ScopeLabels[(int)scope];
    internal static string TrimIntro(string intro,int max=72)
    {
        var clean=string.Join(" ",intro.Split(['\r','\n'],StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if(clean.Length<=max) return clean;
        int len=max;
        if(len<clean.Length && char.IsLowSurrogate(clean[len])) len--;
        return clean[..len]+"…";
    }
    public static Page Discover()=>new("发现",p=>{
        p.Add("多书源搜索",()=>SearchBox(p,keepHistory:true),$"当前范围：{ScopeLabel(CurrentScope)}",symbol:"magnifyingglass");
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
        },hint:"可选全部、按书名或按作者");
        var sources=Db.Sources().Where(s=>s.Runnable).ToList();
        if (sources.Count==0) p.Add("暂无可用的文字书源，请在「设置 → 书源管理」中导入或查看原因。");
        foreach(var src in sources) {
            bool hasSearch=src.Rule("searchUrl")!="";
            var categories=src.Categories().ToArray();
            if(!hasSearch && categories.Length==0) continue;
            p.Header(src.Name);
            if(hasSearch) p.Add("在此书源搜索",()=>SearchBox(p,only:src),src.Name,symbol:"magnifyingglass");
            foreach(var option in categories)
                p.Add(option.Name,()=>p.Push(new OnlineSearchPage(option.Name,[src],"",option.Url,null,SearchScope.All,runImmediately:true)));
        }
    });
    static void SearchBox(UIViewController p,string term="",Entry? previous=null,Source? only=null,string? excludeSourceUrl=null,bool keepHistory=false)
    {
        Source[] all=only==null ? Db.Sources().Where(s=>excludeSourceUrl==null || s.Url!=excludeSourceUrl).ToArray():[only];
        var sources=all.Where(s=>s.Runnable && s.Rule("searchUrl")!="").ToArray();
        if(sources.Length==0) {
            string msg=excludeSourceUrl!=null?"当前没有其他可用的书源。":all.Length==0?"请前往「设置 → 书源管理」导入书源。":"请前往「设置 → 书源管理」检查启用状态、HTTPS 地址和搜索规则。";
            p.Notice("暂无可搜索的书源",msg);return;
        }
        var scope=only!=null || excludeSourceUrl!=null ? SearchScope.All : CurrentScope;
        bool immediate=!string.IsNullOrWhiteSpace(term) && excludeSourceUrl!=null;
        if(immediate) scope=SearchScope.Title;
        string title=only?.Name??"多书源搜索";
        p.Push(new OnlineSearchPage(title,sources,term,null,previous,scope,runImmediately:immediate,keepHistory:keepHistory));
    }
    internal static async Task<Book> SaveToShelf(Book book,Entry? previous,CancellationToken ct)
    {
        var existing=Db.ShelfPosition(book.Id)!=null;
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
    internal static Page OnlineDetail(Result hit,Entry? previous)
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
                    UI.Say("详情加载失败");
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
                p.Add("目录",()=>p.Push(Contents(book,(q,c,r)=>Read(q,book,c,r))),$"共 {book.Chapters.Length} 章，可查看并试读",symbol:"list.bullet");
            } else {
                p.Add("目录加载失败",LoadNow,(loadError??"未能获取目录")+"，可重试",symbol:"exclamationmark.triangle");
            }
            p.Add("来源",()=>SearchBox(p,title,previous,excludeSourceUrl:hit.Source.Url),
                $"{hit.Source.Name} · 可在其他来源中搜索此书",symbol:"arrow.triangle.2.circlepath");
            string bookId=loaded?.Id ?? Book.Key(hit.Link);
            if(Db.ShelfPosition(bookId) is {} existing) {
                bool hasProgress=existing.Modified>0;
                string readTitle=hasProgress?"继续阅读":"开始阅读";
                string readDetail=loaded!=null && existing.Chapter>=0 && existing.Chapter<loaded.Chapters.Length
                    ? loaded.Chapters[existing.Chapter].Title
                    : (hasProgress ? $"第 {existing.Chapter+1} 章" : "从第一章开始");
                p.Add(readTitle,()=>p.Work("正在打开图书",async ct=>{
                    var saved=await Storage(db=>db.Open(bookId,false),ct);
                    var latest=Db.ShelfPosition(bookId) ?? existing;
                    int c=Math.Clamp(latest.Chapter,0,saved.Chapters.Length-1);
                    await EnsureChapter(saved,c,ct);
                    ct.ThrowIfCancellationRequested();
                    if(p.NavigationController?.TopViewController==p) p.Push(new Reader(saved,c,latest.Row));
                }),readDetail,symbol:"book.fill");
                p.Add("从书架移除",()=>ConfirmRemoveBook(p,bookId,title,p.Refresh),destructive:true);
            } else if(loaded!=null) {
                var book=loaded;
                p.Add("加入书架",()=>p.Work("正在加入书架",async ct=>{
                    await SaveToShelf(book,previous,ct);
                    UI.SuccessHaptic();
                    p.Refresh();
                    UI.Report($"已将《{book.Title}》加入书架");
                }),$"共 {book.Chapters.Length} 章，加入后可在书架阅读",symbol:"plus.circle.fill");
            }
        });
        detail.BeginInvokeOnMainThread(LoadNow);
        return detail;
    }
}

class Editor(Source? source) : UIViewController
{
    readonly UITextView input=new();
    string saved="";
    void Leave()
    {
        void Close()=>NavigationController?.PopViewController(UI.Animate);
        if((input.Text??"")==saved) Close();
        else this.Ask("放弃修改？","尚未保存的内容会丢失。","放弃",Close,true);
    }
    public override bool AccessibilityPerformEscape()
    {
        Leave();
        return true;
    }
    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        Title="书源 JSON";
        View!.BackgroundColor=UIColor.SystemBackground;
        input.Text=source?.Json??"{\n  \"bookSourceName\": \"\",\n  \"bookSourceGroup\": \"\",\n  \"bookSourceUrl\": \"https://\"\n}";
        input.AccessibilityLabel="书源 JSON，bookSourceGroup 为分组";
        input.Font=UIFont.PreferredBody; input.AdjustsFontForContentSizeCategory=true;
        input.AutocorrectionType=UITextAutocorrectionType.No;
        input.AutocapitalizationType=UITextAutocapitalizationType.None;
        input.SpellCheckingType=UITextSpellCheckingType.No;
        input.SmartQuotesType=UITextSmartQuotesType.No;
        input.SmartDashesType=UITextSmartDashesType.No;
        saved=input.Text??"";
        input.TranslatesAutoresizingMaskIntoConstraints=false;
        View.AddSubview(input);
        var safe=View.SafeAreaLayoutGuide;
        NSLayoutConstraint.ActivateConstraints([input.LeadingAnchor.ConstraintEqualTo(safe.LeadingAnchor),
            input.TrailingAnchor.ConstraintEqualTo(safe.TrailingAnchor),input.TopAnchor.ConstraintEqualTo(safe.TopAnchor),
            input.BottomAnchor.ConstraintEqualTo(View.KeyboardLayoutGuide.TopAnchor)]);
        // Cancel replaces the back button, because going back would drop unsaved text without a word.
        NavigationItem.LeftBarButtonItem=new UIBarButtonItem(UIBarButtonSystemItem.Cancel,(_,_)=>Leave());
        NavigationItem.RightBarButtonItem=new UIBarButtonItem("保存",UIBarButtonItemStyle.Done,(_,_)=>{
            try {
                var value=Source.Parse(input.Text??"").Single();
                if(source!=null && source.Url!=value.Url) throw new InvalidDataException("编辑时请保留原书源网址。如需更换请新建。");
                if(source==null && Db.FindSource(value.Url)!=null) throw new InvalidDataException("此网址已存在，请在原书源中编辑。");
                Db.SaveSources([value]);
                UI.Report($"已保存{value.Name}");
                NavigationController?.PopViewController(UI.Animate);
            } catch(Exception ex){this.Notice("书源格式有误",ex.Message);}
        });
    }
}
