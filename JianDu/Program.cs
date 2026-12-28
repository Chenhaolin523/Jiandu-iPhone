using Foundation;
using UIKit;
using JavaScriptCore;
using ReadBox;

System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
UIApplication.Main(args,null,typeof(App));

[Register("App")]
public class App : UIApplicationDelegate
{
    public override bool AccessibilityPerformMagicTap()=>State.MagicTap?.Invoke()??AudioPlayer.Shared.PerformMagicTap();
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
        bool libraryReady=false;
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
            libraryReady=true;
            var tabs = new RootTabController();
            UINavigationController Tab(Page page,string icon) {
                var nav=new UINavigationController(page) {
                    TabBarItem = new UITabBarItem(page.Title,UIImage.GetSystemImage(icon),0)
                };
                nav.NavigationBar.PrefersLargeTitles=true;
                return nav;
            }
            tabs.AttachNavigationControllers([Tab(Screens.Shelf(),"books.vertical"),Tab(Screens.Discover(),"safari"),
                                              Tab(Screens.Settings(),"gearshape")]);
            Window.RootViewController = tabs;
        } catch (Exception ex) {
#if READBOX_PREVIEW
            if(NSProcessInfo.ProcessInfo.Arguments.Any(a=>a is "--layout-review" or "--startup-review"))
                File.WriteAllText(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),"startup-error.txt"),ex.ToString());
#endif
            string title=libraryReady?"主界面无法显示":"书库无法打开";
            Window.RootViewController = new UINavigationController(new Page(title,p=>
                p.Add("请保留应用和数据，重新启动后再试。", null,ex.Message)));
        }
        Window.MakeKeyAndVisible();
        if(options?.UrlContexts is {Count:>0} incoming)
            BeginInvokeOnMainThread(()=>OpenUrlContexts(scene,incoming));
#if READBOX_PREVIEW
        if(NSProcessInfo.ProcessInfo.Arguments.Contains("--startup-review")) Preview.Startup(Window);
        else if(NSProcessInfo.ProcessInfo.Arguments.Contains("--layout-review")) Preview.Run(Window);
#endif
    }

    public override void OpenUrlContexts(UIScene scene,NSSet<UIOpenUrlContext> contexts)
    {
        if(contexts is not {Count:>0} || Window?.RootViewController is not UITabBarController tabs) return;
        var urls=contexts.ToArray<UIOpenUrlContext>().Select(c=>c.Url).Where(u=>u.IsFileUrl && u.Path!=null).ToArray();
        OpenDocuments(tabs,urls);
    }
    internal static void OpenDocuments(UITabBarController tabs,NSUrl[] urls)
    {
        if(urls.Length==0 || tabs.ViewControllers?.FirstOrDefault() is not UINavigationController nav ||
            nav.ViewControllers?.FirstOrDefault() is not Page shelf) return;
        bool keepPage=HasPresentation(tabs,nav);
        if(!keepPage) {
            tabs.SelectedIndex=0;
            nav.PopToRootViewController(false);
        }
        shelf.Work("正在读取外部书籍",async ct=>{
            int count=0;
            var failures=new List<string>();
            foreach(var url in urls) {
                ct.ThrowIfCancellationRequested();
                try {
                    await Screens.ImportDocument(url,ct);
                    count++;
                } catch(Exception ex) when(ex is not OperationCanceledException) {
                    failures.Add($"{url.LastPathComponent}，{ex.Message}");
                }
            }
            string summary=$"已导入 {count} 本书"+(failures.Count==0?"":$"，{failures.Count} 本失败");
            if(count>0) UI.SuccessHaptic();
            string detail=string.Join("\n",failures);
            if(keepPage || HasPresentation(tabs,nav) || nav.TopViewController!=shelf || tabs.SelectedViewController!=nav) {
                shelf.ImportResult=(summary,detail);
                UI.Say(summary+"，可在书架查看");
            } else {
                shelf.ImportResult=null;
                shelf.Notice(summary,detail);
            }
            if(shelf.IsViewLoaded) shelf.Refresh();
        });
    }
    static bool HasPresentation(UITabBarController tabs,UINavigationController shelf)
    {
        bool Occupied(UIViewController? vc)=>vc?.PresentedViewController!=null || vc?.GetTransitionCoordinator()!=null;
        var selected=tabs.SelectedViewController;
        return Occupied(tabs) || Occupied(selected) || Occupied((selected as UINavigationController)?.TopViewController)
            || Occupied(shelf) || Occupied(shelf.TopViewController);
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