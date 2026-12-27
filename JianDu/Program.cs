using Foundation;
using UIKit;
using JavaScriptCore;
using ReadBox;

System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
UIApplication.Main(args,null,typeof(App));

[Register("App")]
public class App : UIApplicationDelegate
{
    public override bool AccessibilityPerformMagicTap()=>State.MagicTap?.Invoke()??false;
    public override UISceneConfiguration GetConfiguration(UIApplication app, UISceneSession session,
        UISceneConnectionOptions options) => new("Reader", session.Role) {
        DelegateClass = new ObjCRuntime.Class(typeof(ReaderScene))
    };
}

[Register("ReaderScene")]
public class ReaderScene : UIWindowSceneDelegate
{
    public override UIWindow? Window { get; set; }
    public override void WillConnect(UIScene scene, UISceneSession session, UISceneConnectionOptions options)
    {
        Window = new UIWindow((UIWindowScene)scene);
        try {
            SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_sqlite3());
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"JianDu");
            Directory.CreateDirectory(dir);
            State.DatabasePath=Path.Combine(dir,"library.sqlite");
            State.Db = new Library(State.DatabasePath);
            if (!State.Prefs.BoolForKey("initialized")) {
                State.Db.Save(Book.Sample);
                State.Prefs.SetBool(true,"initialized");
            }
            var tabs = new UITabBarController();
            UINavigationController Tab(Page page,string icon) => new(page) {
                TabBarItem = new UITabBarItem(page.Title,UIImage.GetSystemImage(icon),0)
            };
            tabs.ViewControllers = [Tab(Screens.Shelf(),"books.vertical"),Tab(Screens.Discover(),"safari"),
                                    Tab(Screens.Settings(),"gearshape")];
            Window.RootViewController = tabs;
        } catch (Exception ex) {
            Window.RootViewController = new UINavigationController(new Page("书库无法打开",p=>
                p.Add("请保留应用和数据，重新启动后再试。", null,ex.Message)));
        }
        Window.MakeKeyAndVisible();
        if(options?.UrlContexts is {Count:>0} incoming)
            BeginInvokeOnMainThread(()=>OpenUrlContexts(scene,incoming));
#if READBOX_PREVIEW
        if(NSProcessInfo.ProcessInfo.Arguments.Contains("--layout-review")) Preview.Run(Window);
#endif
    }

    public override void OpenUrlContexts(UIScene scene,NSSet<UIOpenUrlContext> contexts)
    {
        if(contexts is not {Count:>0} || Window?.RootViewController is not UITabBarController tabs ||
            tabs.ViewControllers?[0] is not UINavigationController nav ||
            nav.ViewControllers?.FirstOrDefault() is not Page shelf) return;
        var urls=contexts.ToArray<UIOpenUrlContext>().Select(c=>c.Url).Where(u=>u.IsFileUrl && u.Path!=null).ToArray();
        if(urls.Length==0) return;
        if(tabs.PresentedViewController!=null) { UI.Say("请关闭当前对话框后重新打开文件");return; }
        tabs.SelectedIndex=0;
        nav.PopToRootViewController(false);
        shelf.Work("正在导入书籍",async ct=>{
            int count=0;
            foreach(var url in urls) {
                ct.ThrowIfCancellationRequested();
                bool access=url.StartAccessingSecurityScopedResource();
                try {
                    var path=url.Path!;
                    if(Path.GetExtension(path).ToLowerInvariant() is not (".txt" or ".epub"))
                        throw new InvalidDataException("请选择 TXT 或 EPUB 文件。");
                    await Screens.ImportBook(path,ct);
                    count++;
                    shelf.Refresh();
                } finally {if(access) url.StopAccessingSecurityScopedResource();}
            }
            shelf.Notice("导入完成",$"已导入 {count} 本书");
        });
    }
}

static class State
{
    public static string DatabasePath="";
    public static Func<bool>? MagicTap;
    public static Library Db = null!;
    public static NSUserDefaults Prefs => NSUserDefaults.StandardUserDefaults;
    public static readonly HttpClient Http = Transport.Client();
    public static readonly Online Web = new(Http,Transform);
    // Only bundled expressions run. A book source never supplies executable code.
    static string Transform(string value,string rule)
    {
        var script = rule.Trim().TrimEnd(';') switch {
            "result.trim()" => "(s => s.trim())",
            "result.toLowerCase()" => "(s => s.toLowerCase())",
            "result.toUpperCase()" => "(s => s.toUpperCase())",
            "decodeURIComponent(result)" => "(s => decodeURIComponent(s))",
            _ => throw new InvalidDataException("此书源需要未支持的脚本。")
        };
        using var context = new JSContext();
        using var function = context.EvaluateScript(script);
        using var input = JSValue.From(value,context);
        using var output = function.Call([input]);
        return context.Exception == null ? output.ToString() : throw new InvalidDataException("书源字段转换失败。");
    }
}