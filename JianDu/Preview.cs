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
            var sample=State.Db.Open(Book.Sample.Id,false);
            await Screens.EnsureChapter(sample,0,default);
            if(sample.Chapters[0].Paragraphs.Length==0) throw new Exception("No cached chapter");
            var reader=new Reader(sample,0,0);
            nav.PushViewController(reader,false);
            await Verify("reader");
            var heading=reader.TableView.GetHeaderView(0);
            if(heading==null || heading.Bounds.Height<1 || heading.AccessibilityLabel!=sample.Chapters[0].Title ||
               !heading.AccessibilityTraits.HasFlag(UIAccessibilityTrait.Header)) throw new Exception("Missing chapter heading");
            var first=reader.TableView.VisibleCells[0];
            if(first.AccessibilityTraits!=UIAccessibilityTrait.StaticText || !string.IsNullOrEmpty(first.AccessibilityHint))
                throw new Exception("Unexpected paragraph role or hint");
            if(first.AccessibilityCustomActions is not {Length:>=3} || reader.ToolbarItems is not {Length:>=2})
                throw new Exception("Missing reader controls");
            if(State.MagicTap?.Invoke()!=true) throw new Exception("Missing Magic Tap");
            await Task.Delay(250);
            if(!reader.ToolbarItems!.Any(item=>item.Title=="暂停")) throw new Exception("Failed to start speech");
            State.MagicTap.Invoke();
            if(!reader.ToolbarItems!.Any(item=>item.Title=="继续")) throw new Exception("Failed to pause");
            State.MagicTap.Invoke();
            if(!reader.ToolbarItems!.Any(item=>item.Title=="暂停")) throw new Exception("Failed to resume");
            report.Add("Magic Tap start/pause/resume controls OK");
            nav.PushViewController(Screens.Preferences(),false);
            await Verify("settings");
            nav.PopViewController(false);
            await Task.Delay(500);
            if(reader.TableView.VisibleCells.Length==0) throw new Exception("Return to reader failed");
            nav.PopToRootViewController(false);
            nav.PushViewController(Screens.Sources(),false);
            await Verify("sources");
            nav.PopToRootViewController(false);
            nav.PushViewController(new Reader(sample,0,0),false);
            await Task.Delay(600);
            var scene=window.WindowScene!;
            string? rotationError=null;
            scene.RequestGeometryUpdate(new UIWindowSceneGeometryPreferencesIOS(UIInterfaceOrientationMask.LandscapeRight),
                error=>rotationError=error.LocalizedDescription);
            for(int i=0;i<40 && window.Bounds.Width<window.Bounds.Height && rotationError==null;i++)
                await Task.Delay(100);
            if(window.Bounds.Width<window.Bounds.Height) throw new Exception(rotationError??"Landscape timeout");
            await Verify("landscape");
            Report("done",string.Join("\n",report));
        } catch(Exception ex) { Report("error",ex.ToString()); }
    }
}
#endif