using Foundation;
using UIKit;
using ReadBox;
using static State;

static class Screens
{
    public static Page Shelf()
    {
        string filter="",group="";
        return new Page("书架",p=> {
            p.Add("导入本地书籍",()=>p.Pick(true,async (path,ct)=> {
                var book=await Task.Run(()=>Import.Read(path),ct);
                ct.ThrowIfCancellationRequested();
                Db.Save(book);
                p.Refresh();
                UI.Say($"已导入{book.Title}，共{book.Chapters.Length}章");
            }),"TXT、EPUB");
            p.Add("搜索图书",()=>SearchBox(p));
            var all=Db.Shelf();
            p.Add("筛选书架",()=>p.Input("书名或作者","留空显示全部",filter,t=>{filter=t;p.Refresh();}),filter);
            var groups=all.Select(x=>x.Group).Where(x=>x!="").Distinct().ToList();
            if (groups.Count>0 || group!="") p.Add("选择分组",()=>p.Push(new Page("分组",q=> {
                foreach(var g in groups.Prepend("")) q.Add(g==""?"所有分组":g,()=>{group=g;q.Back();},selected:g==group);
            })),group==""?"所有分组":group);
            var entries=all.Where(x=>(group==""||x.Group==group) &&
                (x.Title+x.Author).Contains(filter,StringComparison.OrdinalIgnoreCase)).ToArray();
            p.Header($"我的书籍，{entries.Length} 本");
            foreach (var e in entries) {
                var desc=string.Join("，",new[]{e.Author,e.Group,e.At.Modified==0 ? $"未读，共 {e.Count} 章":
                    $"第 {Math.Min(e.Count,e.At.Chapter+1)} 章，共 {e.Count} 章，第 {e.At.Row+1} 段"}.Where(s=>s!=""));
                p.Add(e.Title,()=>p.Push(Detail(e.Id)),desc,e.Cover);
            }
        });
    }

    static Page Detail(string id) => new("图书详情",p=> {
        var e=Db.Shelf().Single(x=>x.Id==id);
        var b=Db.Open(id);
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
                Db.Save(fresh);p.Refresh();UI.Say($"新增{fresh.Chapters.Length-b.Chapters.Length}章");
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
        p.Push(new Reader(book,c,r));
    });
    public static async Task EnsureChapter(Book b,int c,CancellationToken ct)
    {
        if (b.Chapters[c].Paragraphs.Length!=0) return;
        var source=Db.Sources().SingleOrDefault(s=>s.Url==b.Source) ?? throw new InvalidDataException("请先恢复对应书源。");
        var loaded=await Web.Load(source,b.Chapters[c],ct);
        ct.ThrowIfCancellationRequested();
        b.Chapters[c]=loaded;
        Db.Save(b);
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
        p.Add("阅读与听书",()=>p.Push(Preferences()));
        p.Add("书源管理",()=>p.Push(Sources()));
        p.Add("备份与恢复",()=>p.Push(Backups()));
        p.Add("WebDAV 同步",()=>p.Push(Sync()));
        p.Add("阅读历史",()=>p.Push(new Page("阅读历史",q=> {
            foreach(var entry in Db.Shelf().Where(e=>e.At.Modified>0))
                q.Add(entry.Title,()=>q.Push(Detail(entry.Id)),DateTimeOffset.FromUnixTimeMilliseconds(entry.At.Modified)
                    .LocalDateTime.ToString("g")+"，"+Duration(entry.Seconds));
        })));
        p.Header("使用帮助");
        p.Add("阅读正文时，点按段落打开操作。旁白用户也可以通过转子选择书签和朗读。");
        p.Add("阅读样式跟随系统字体和显示设置。应用朗读由你主动启动，离开正文会停止。");
    });

    public static int Option(string key,int count)=>Math.Clamp((int)Prefs.IntForKey(key),0,count-1);
    public static readonly int[] Minutes=[0,10,20,30,60];
    public static readonly float[] Speeds=[1,.75f,1.25f,1.5f,1.75f];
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
        Choice("阅读方式","mode",["连续滚动","按屏阅读"]);
        Choice("朗读速度","speed",Speeds.Select(x=>$"{x} 倍").ToArray());
        Choice("定时停止","sleep",Minutes.Select(x=>x==0?"关闭":$"{x} 分钟").ToArray());
    });

    static Page Backups()=>new("备份与恢复",p=>{
        p.Add("导出书架备份",()=>p.Work("正在整理书架",async ct=>{
            if(Db.Shelf().Count==0) throw new InvalidDataException("书架为空。");
            var file=Path.Combine(Path.GetTempPath(),$"JianDu-{Guid.NewGuid():N}.zip");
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
        p.Add("从简读 ZIP 恢复",()=>p.Pick(false,async (file,ct)=>{
            var items=await Task.Run(()=>Backup.Read(file),ct);
            ct.ThrowIfCancellationRequested();
            p.Ask("恢复书架？",$"备份中有 {items.Count} 本书。已有书籍会跳过。","恢复",()=>{
                int count=Db.Restore(items);UI.Say($"已恢复{count}本书");p.NavigationItem.Prompt=$"已恢复 {count} 本书";
            });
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
                var merged=await new Dav(Http).Sync(Db.Export(),folder,account,secret,ct);
                Db.Apply(merged);p.Notice("同步完成","已合并相同书籍的进度和书签。");
            }),true);
        });
        p.Add("同步会上传书籍标识、位置、时间和书签摘录。进度以较新的为准，书签取并集，已删除书签可能重新出现。不会上传书籍文件或书源。");
    });

    static Page Sources()=>new("书源管理",p=>{
        p.Add("导入 JSON 文件",()=>p.Pick(false,async (file,ct)=>{
            if(new FileInfo(file).Length>4*1024*1024) throw new InvalidDataException("请选择 4 MB 以内的书源文件。");
            var json=await File.ReadAllTextAsync(file,ct);
            var accepted=new List<Source>();
            int skipped=0;
            using var doc=System.Text.Json.JsonDocument.Parse(json);
            IEnumerable<System.Text.Json.JsonElement> elements=doc.RootElement.ValueKind==System.Text.Json.JsonValueKind.Array?
                doc.RootElement.EnumerateArray():new[]{doc.RootElement};
            foreach(var element in elements) {
                try { accepted.Add(Source.Parse(element.GetRawText()).Single()); }
                catch(Exception) { skipped++; }
            }
            if (accepted.Count==0) throw new InvalidDataException("没有有效的 HTTPS 书源。");
            p.Ask("确认导入", $"可导入 {accepted.Count} 个，跳过 {skipped} 个。同网址会覆盖。请只导入可信且获授权的书源。",
                "导入",()=>{Db.SaveSources(accepted);p.Refresh();UI.Say("已导入");});
        }));
        p.Add("新建书源",()=>p.Push(new Editor(null)));
        foreach(var g in Db.Sources().GroupBy(s=>s.Group)) {
            p.Header(g.Key==""?"未分组":g.Key);
            foreach(var source in g) p.Add(source.Name,()=>p.Push(new Page(source.Name,q=>{
                q.Add("编辑 JSON 和分组",()=>q.Push(new Editor(source)));
                q.Add("检测首页连接",()=>q.Work("正在检测",async ct=>{
                    await Web.Test(source,ct);q.Notice("首页可访问","搜索、目录和正文规则需另行验证。");
                }));
                q.Add("移除书源",()=>q.Ask("移除书源？","尚未缓存的章节将无法加载。","移除",()=>{Db.RemoveSource(source.Url);q.Back();},true));
            })),source.Url);
        }
    });

    public static Page Discover()=>new("发现",p=>{
        p.Add("多书源搜索",()=>SearchBox(p));
        p.Add("管理书源",()=>p.Push(Sources()));
        var sources=Db.Sources();
        if (sources.Count==0) p.Add("尚未添加书源。可导入有权访问的 HTTPS 书源。");
        foreach(var src in sources) {
            p.Header(src.Name);
            p.Add("在此书源搜索",()=>SearchBox(p,only:src),src.Name);
            foreach(var option in src.Categories())
                p.Add(option.Name,()=>Find(p,[src],"",option.Url,null));
        }
    });
    static void SearchBox(Page p,string term="",Entry? previous=null,Source? only=null)
    {
        Source[] sources=only==null ? Db.Sources().ToArray():[only];
        if (sources.Length==0) {p.Push(Sources());return;}
        p.Input("搜索图书",$"将在 {sources.Length} 个书源中搜索",term,q=>{
            if(q!="") Find(p,sources,q,null,previous);
        });
    }
    static void Find(Page p,Source[] sources,string q,string? category,Entry? previous)
    {
        p.Work("正在查找图书",async ct=>{
            using var gate=new SemaphoreSlim(4);
            var responses=await Task.WhenAll(sources.Select(async s=>{
                await gate.WaitAsync(ct);
                try { return (Hits:await Web.Search(s,q,ct,category),Error:""); }
                catch(Exception ex) when(ex is not OperationCanceledException){return (Hits:Array.Empty<Result>(),Error:s.Name+"，"+ex.Message);}
                finally {gate.Release();}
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
                    list.Ask("加入书架？",$"{book.Title}，共 {book.Chapters.Length} 章。"+(previous==null?"":"新版本会独立保存，按章名尝试定位。"),"加入",()=>{
                        var existing=Db.Shelf().Any(e=>e.Id==book.Id);
                        Db.Save(book);
                        if(previous!=null && !existing) {
                            var old=Db.Open(previous.Id).Chapters;
                            if(previous.At.Chapter<old.Length) {
                                int n=Array.FindIndex(book.Chapters,c=>c.Title==old[previous.At.Chapter].Title);
                                if(n>=0) Db.Move(book.Id,n,0);
                            }
                        }
                        list.Push(Detail(book.Id));
                    });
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
                NavigationController!.PopViewController(UI.Animate);
            } catch(Exception ex){this.Notice("书源格式有误",ex.Message);}
        });
    }
}