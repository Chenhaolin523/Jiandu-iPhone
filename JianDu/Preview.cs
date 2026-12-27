#if READBOX_PREVIEW
using UIKit;
using ReadBox;

// Compiled only for simulator CI. All content here comes from the built-in sample.
static class Preview
{
    public static async void Run(UIWindow window)
    {
        var root=Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        void Report(string step,string text)=>File.WriteAllText(Path.Combine(root,step+".txt"),text);
        try {
            await Task.Delay(1000);
            var tabs=(UITabBarController)window.RootViewController!;
            var nav=(UINavigationController)tabs.SelectedViewController!;
            var report=new List<string>();
            async Task Verify(string page) {
                window.LayoutIfNeeded();
                await Task.Delay(650);
                var vc=(UITableViewController)nav.TopViewController!;
                var table=vc.TableView;
                var visible=table.VisibleCells;
                if(visible.Length==0) throw new Exception(page+" empty");
                foreach(var cell in visible) {
                    if(!cell.IsAccessibilityElement || string.IsNullOrWhiteSpace(cell.AccessibilityLabel))
                        throw new Exception(page+" missing label");
                    if(cell.Bounds.Height<44 || cell.Bounds.Width>table.Bounds.Width+1)
                        throw new Exception(page+" invalid target "+cell.Bounds);
                }
                report.Add($"{page} screen={window.Bounds} safeArea={table.AdjustedContentInset} font={UI.BodyFont.PointSize} visible={visible.Length}");
                using var renderer=new UIGraphicsImageRenderer(window.Bounds.Size);
                using var snapshot=renderer.CreateImage(_=>window.DrawViewHierarchy(window.Bounds,true));
                using var data=snapshot.AsPNG() ?? throw new Exception("Missing PNG");
                if(!data.Save(Path.Combine(root,page+".png"),true)) throw new Exception("Cannot save snapshot");
                Report(page,string.Join("\n",report));
                await Task.Delay(350);
            }
            await Verify("shelf");
            var sample=Book.Sample;
            var reader=new Reader(sample,0,0);
            nav.PushViewController(reader,false);
            await Verify("reader");
            var first=reader.TableView.VisibleCells[0];
            if(first.AccessibilityCustomActions is not {Length:>=3} || reader.ToolbarItems is not {Length:>=2})
                throw new Exception("Missing reader controls");
            nav.PushViewController(Screens.Preferences(),false);
            await Verify("settings");
            nav.PopViewController(false);
            await Task.Delay(500);
            if(reader.TableView.VisibleCells.Length==0) throw new Exception("Return to reader failed");
            nav.PopToRootViewController(false);
            nav.PushViewController(Screens.Sources(),false);
            await Verify("sources");
            Report("done",string.Join("\n",report));
        } catch(Exception ex) { Report("error",ex.ToString()); }
    }
}
#endif