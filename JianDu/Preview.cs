#if READBOX_PREVIEW
using UIKit;
using ReadBox;

// Compiled only for simulator CI. All content here comes from the built-in sample.
static class Preview
{
    public static async void Startup(UIWindow window)
    {
        string folder=Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        try {
            await Task.Delay(1500);
            if(window.RootViewController is not RootTabController tabs ||
               tabs.ViewControllers is not { Length:3 } pages)
                throw new Exception("Missing ReadBox tabs");
            var log=new List<string>();
            foreach(int i in new[]{0,1,2,0}) {
                tabs.SelectedIndex=i;
                await Task.Delay(450);
                window.LayoutIfNeeded();
                var nav=(UINavigationController)pages[i];
                var page=(Page)nav.TopViewController!;
                var player=tabs.MiniBar;
                var bar=tabs.TabBar;
                if(page.Title!=new[]{"书架","发现","设置"}[i] || page.TableView.VisibleCells.Length==0 ||
                   player.Window!=window || !player.Hidden || !player.AccessibilityElementsHidden ||
                   bar.Window!=window || bar.Hidden)
                    throw new Exception($"Tab {i} did not appear cleanly without idle mini player");
                log.Add($"{page.Title} tabBar={bar.ConvertRectToView(bar.Bounds,window)}");
            }
            var book=State.Db.Open(Book.Sample.Id);
            if(book.Chapters.Length!=2 || book.Chapters[1].Paragraphs.Length!=3)
                throw new Exception("Sample text missing");
            if(Foundation.NSProcessInfo.ProcessInfo.Arguments.Contains("--upgraded")) {
                var entry=State.Db.Shelf().Single(e=>e.Id==book.Id);
                if(entry.At.Chapter!=1 || entry.At.Row!=2 || entry.Seconds!=91 ||
                   State.Db.Marks(book.Id).Single().Label!="legacy mark" ||
                   State.Db.Sources().Single().Url!="https://legacy.invalid" ||
                   State.Db.History().Count!=0)
                    throw new Exception("Upgrade changed saved data");
                log.Add("Build 7 schema: text, position, time, bookmark, source and history OK");
            }
            var shelf=(UINavigationController)pages[0];
            var saved=State.Db.Shelf().Single(e=>e.Id==book.Id).At;
            shelf.PushViewController(new Reader(book,saved.Chapter,saved.Row),false);
            await Task.Delay(700);
            if(shelf.TopViewController is not Reader reader || reader.TableView.VisibleCells.Length==0 ||
               !tabs.MiniBar.Hidden || !tabs.MiniBar.AccessibilityElementsHidden)
                throw new Exception("Cannot open reader or hide mini player");
            if(State.Db.ShelfPosition(book.Id)!=saved) throw new Exception("Opening a book changed its progress time");
            if(shelf.OverrideUserInterfaceStyle!=reader.OverrideUserInterfaceStyle) throw new Exception("Reader bars do not follow the page theme");
            if(!reader.AccessibilityPerformMagicTap()) throw new Exception("Failed to start audio session");
            await Task.Delay(150);
            if(!reader.AccessibilityPerformMagicTap()) throw new Exception("Failed to pause audio session");
            shelf.PopToRootViewController(false);
            await Task.Delay(700);
            window.LayoutIfNeeded();
            if(tabs.MiniBar.Hidden || tabs.MiniBar.AccessibilityElementsHidden || shelf.TopViewController?.Title!="书架")
                throw new Exception("Mini player missing while audio session is active");
            var pRect=tabs.MiniBar.ConvertRectToView(tabs.MiniBar.Bounds,window);
            var bRect=tabs.TabBar.ConvertRectToView(tabs.TabBar.Bounds,window);
            if(pRect.Height<44 || pRect.Width<200 || pRect.Y<0 || pRect.Y+pRect.Height>bRect.Y+1 ||
               shelf.AdditionalSafeAreaInsets.Bottom+1<pRect.Height)
                throw new Exception($"Player or tab bar overlaps: player={pRect} tabBar={bRect}");
            AudioPlayer.Shared.Stop();
            await Task.Delay(300);
            if(!tabs.MiniBar.Hidden || !tabs.MiniBar.AccessibilityElementsHidden)
                throw new Exception("Mini player remained visible after releasing audio session");
            var resumed=State.Db.Shelf().Single(e=>e.Id==book.Id).At;
            if(resumed.Chapter!=saved.Chapter || resumed.Row!=saved.Row)
                throw new Exception("Returning to the shelf changed saved position");
            var table=((Page)shelf.TopViewController!).TableView;
            var header=table.GetHeaderView(table.NumberOfSections()-1);
            if(header==null || !header.IsAccessibilityElement || !header.AccessibilityTraits.HasFlag(UIAccessibilityTrait.Header) ||
               header.AccessibilityLabel?.Contains("我的书籍")!=true)
                throw new Exception("Missing accessible shelf heading");
            log.Add("Shelf heading, reader and retained position on return OK");
            File.WriteAllLines(Path.Combine(folder,"startup-ok.txt"),log);
        } catch(Exception ex) {
            string error=Path.Combine(folder,"startup-error.txt");
            if(!File.Exists(error)) File.WriteAllText(error,ex.ToString());
        }
    }

    public static async void Run(UIWindow window)
    {
        var root=Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        void Report(string step,string text)=>File.WriteAllText(Path.Combine(root,step+".txt"),text);
        var layoutErrors=new List<string>();
        try {
            await Task.Delay(1000);
            var tabs=(UITabBarController)window.RootViewController!;
            var nav=(UINavigationController)tabs.SelectedViewController!;
            var report=new List<string>();
            static IEnumerable<UIView> Descendants(UIView view) {
                foreach(var child in view.Subviews) {
                    if(child.Hidden) continue;
                    yield return child;
                    foreach(var nested in Descendants(child)) yield return nested;
                }
            }
            void Capture(string page) {
                using var renderer=new UIGraphicsImageRenderer(window.Bounds.Size);
                using var snapshot=renderer.CreateImage(_=>window.DrawViewHierarchy(window.Bounds,true));
                using var data=snapshot.AsPNG() ?? throw new Exception("Missing PNG");
                if(!data.Save(Foundation.NSUrl.FromFilename(Path.Combine(root,page+".png")),true)) throw new Exception("Cannot save snapshot");
            }
            async Task Verify(string page) {
                window.LayoutIfNeeded();
                await Task.Delay(650);
                var vc=(UITableViewController)nav.TopViewController!;
                var table=vc.TableView;
                table.LayoutIfNeeded();
                var visible=table.VisibleCells;
                if(visible.Length==0) throw new Exception(page+" empty");
                foreach(var cell in visible) {
                    cell.LayoutIfNeeded();
                    static bool Labeled(UIView item)=>item.IsAccessibilityElement && !string.IsNullOrWhiteSpace(item.AccessibilityLabel);
                    static string Describe(UIView item)=>$"{item.GetType().Name} {item.AccessibilityIdentifier} element={item.IsAccessibilityElement} label={item.AccessibilityLabel} size={item.Bounds}";
                    if(cell is BookTopCell || cell is MenuCell) {
                        var children=Descendants(cell.ContentView).ToArray();
                        var commands=children.OfType<UIButton>().ToArray();
                        if(!commands.Any(b=>Labeled(b) && b.Bounds.Height>=44 && b.Bounds.Width>=44))
                            layoutErrors.Add($"{page} {cell.GetType().Name} command: "+string.Join(" | ",commands.Select(Describe)));
                        if(cell is BookTopCell && !children.OfType<UILabel>().Any(l=>Labeled(l) && l.AccessibilityTraits.HasFlag(UIAccessibilityTrait.Header)))
                            layoutErrors.Add(page+" missing book heading");
                    } else if(cell is CoverGridCell grid) {
                        if(grid.Tiles.Length==0 || !grid.Tiles.All(t=>Labeled(t) && t.Bounds.Width>=44))
                            layoutErrors.Add(page+" invalid cover tile");
                    } else if(!Labeled(cell)) layoutErrors.Add(page+" missing label: "+Describe(cell));
                    if(cell.Bounds.Height<44 || cell.Bounds.Width>table.Bounds.Width+1)
                        layoutErrors.Add(page+" invalid target: "+Describe(cell));
                }
                report.Add($"{page} screen={window.Bounds} safeArea={table.AdjustedContentInset} font={UI.BodyFont.PointSize} visible={visible.Length}");
                Capture(page);
                Report(page,string.Join("\n",report));
                await Task.Delay(350);
            }
            // The list is checked first, because large text always uses it.
            State.Prefs.SetInt(1,"shelfView");
            ((Page)nav.TopViewController!).Refresh();
            await Verify("shelf");
            var sample=State.Db.Open(Book.Sample.Id,false);
            await Screens.EnsureChapter(sample,0,default);
            if(sample.Chapters[0].Paragraphs.Length==0) throw new Exception("No cached chapter");
            var rootPage=(Page)nav.TopViewController!;
            var list=rootPage.TableView;
            int lastSection=(int)list.NumberOfSections()-1;
            var bookPath=Foundation.NSIndexPath.FromRowSection((int)list.NumberOfRowsInSection(lastSection)-1,lastSection);
            var entry=rootPage.GetCell(list,bookPath);
            if(entry.AccessibilityCustomActions?.Any(a=>a.Name=="从书架移除")!=true ||
                rootPage.GetContextMenuConfiguration(list,bookPath,CoreGraphics.CGPoint.Empty)==null)
                throw new Exception("Missing shelf actions");
            if(!UI.Large) {
                var extras=new[]{"归途","春天里的一封长信","海风和灯塔","夜航手记"};
                foreach(string name in extras) State.Db.Save(Book.Sample with {Id="layout-"+name,Title=name,Author="示例作者"});
                State.Db.MarkOpened(sample.Id);
                State.Prefs.SetInt(0,"shelfView");
                rootPage.Refresh();
                await Verify("shelf-covers");
                if(list.VisibleCells.OfType<CoverGridCell>().SelectMany(x=>x.Tiles).FirstOrDefault() is not {} tile ||
                   tile.AccessibilityCustomActions?.Any(a=>a.Name=="从书架移除")!=true) throw new Exception("Missing cover actions");
                foreach(string name in extras) State.Db.Delete("layout-"+name);
            }
            nav.PushViewController(Screens.Detail(sample),false);
            await Verify("detail");
            nav.PopToRootViewController(false);
            State.Prefs.SetInt(1,"shelfView");
            rootPage.Refresh();
            await Task.Delay(300);
            var downloads=DownloadCenter.Shared;
            var fixture=downloads.PreviewJob(sample);
            DownloadSheet.Show();
            await Task.Delay(1000);
            if(UI.Top() is not DownloadSheet sheet || !sheet.IsViewLoaded) throw new Exception("Download sheet did not open");
            var controls=Descendants(sheet.View!).ToArray();
            if(!controls.OfType<UIProgressView>().Any(p=>p.AccessibilityValue=="50%") ||
                !controls.OfType<UIButton>().Any(b=>b.AccessibilityIdentifier=="download.hide" && b.Bounds.Height>=44) ||
                !controls.OfType<UIButton>().Any(b=>b.AccessibilityIdentifier=="download.cancel" && b.Bounds.Height>=44))
                throw new Exception("Missing download progress or commands");
            Capture("download");
            sheet.AccessibilityPerformEscape();
            for(int i=0;i<50 && (DownloadSheet.Visible || tabs.PresentedViewController!=null);i++) await Task.Delay(100);
            await Task.Delay(500);
            var bubble=tabs.View!.Subviews.OfType<DownloadBubble>().Single();
            var tabFrame=tabs.TabBar.ConvertRectToView(tabs.TabBar.Bounds,tabs.View);
            if(bubble.Hidden || bubble.AccessibilityValue!="50%" || bubble.AccessibilityCustomActions is not {Length:>=2} ||
                bubble.Frame.Y+bubble.Frame.Height>tabFrame.Y+1)
                throw new Exception($"Bad floating button placement or actions {bubble.Frame}, tab bar {tabFrame}");
            Capture("bubble");
            downloads.Cancel(fixture,quiet:true);
            report.Add("Download progress, hide, floating controls and tab clearance OK");
            rootPage.RowSelected(list,bookPath);
            for(int i=0;i<60 && nav.TopViewController is not Reader;i++) await Task.Delay(100);
            if(nav.TopViewController is not Reader reader) throw new Exception("Shelf did not open reader");
            report.Add("Shelf rotor, context menu and direct reading OK");
            await Verify("reader");
            var heading=reader.TableView.GetHeaderView(0);
            if(heading==null || heading.Bounds.Height<1 || heading.AccessibilityLabel!=sample.Chapters[0].Title ||
               !heading.AccessibilityTraits.HasFlag(UIAccessibilityTrait.Header)) throw new Exception("Missing chapter heading");
            var first=reader.TableView.VisibleCells[0];
            if(first.AccessibilityTraits!=UIAccessibilityTrait.StaticText || !string.IsNullOrEmpty(first.AccessibilityHint))
                throw new Exception("Unexpected paragraph role or hint");
            if(first.AccessibilityCustomActions is {Length:>0} || reader.ToolbarItems is not {Length:>=2})
                throw new Exception("Unexpected reader paragraph rotor actions or missing toolbar controls");
            await reader.VerifyReading();
            report.Add("Continuous chapter sections, previous chapter and adjustable buttons OK");
            if(!reader.AccessibilityPerformMagicTap()) throw new Exception("Reader Magic Tap failed");
            await Task.Delay(250);
            if(!reader.ToolbarItems!.Any(item=>item.CustomView?.AccessibilityLabel=="暂停")) throw new Exception("Failed to start speech");
            Capture("playing");
            if(!reader.TableView.AccessibilityPerformMagicTap()) throw new Exception("Table Magic Tap pause failed");
            if(!reader.ToolbarItems!.Any(item=>item.CustomView?.AccessibilityLabel=="播放")) throw new Exception("Failed to pause to Play label");
            if(!reader.AccessibilityPerformMagicTap()) throw new Exception("Reader Magic Tap resume failed");
            if(!reader.ToolbarItems!.Any(item=>item.CustomView?.AccessibilityLabel=="暂停")) throw new Exception("Failed to resume");
            report.Add("Magic Tap responder-chain start/pause/resume controls OK");
            reader.VerifyInterruptions();
            report.Add("Interruption restart, no unsolicited resume and remote control cleanup OK");
            await reader.VerifyChoices();
            report.Add("Paragraph choices while listening, highlighted sentence and countdown OK");
            Report("speech-start",string.Join("\n",report));
            await reader.VerifySpeechQueue(progress=>Report("speech-progress",progress));
            report.Add("Silent playback seek and single title plus sentence on paused chapter jump OK");
            report.Add("Six sample paragraphs across two chapters, stale callbacks after seek and pause OK");
            Report("speech-done",string.Join("\n",report));
            var prefs=Screens.Preferences();
            nav.PushViewController(prefs,false);
            await Verify("settings");
            var speedPath=Foundation.NSIndexPath.FromRowSection(0,1);
            var speedCell=prefs.TableView.CellAt(speedPath) ?? prefs.GetCell(prefs.TableView,speedPath);
            if(speedCell.AccessibilityLabel!="朗读速度") throw new Exception("Speed row moved: "+speedCell.AccessibilityLabel);
            if(!speedCell.AccessibilityTraits.HasFlag(UIAccessibilityTrait.Adjustable))
                throw new Exception("Speed row is not adjustable");
            int beforePct=Screens.SpeechPercent;
            speedCell.AccessibilityIncrement();
            if(Screens.SpeechPercent!=Math.Min(100,beforePct+5)) throw new Exception("Speed +5% failed");
            speedCell.AccessibilityDecrement();
            if(Screens.SpeechPercent!=beforePct) throw new Exception("Speed -5% failed");
            report.Add("Preferences 5% adjustable speech speed rotor OK");
            nav.PopViewController(false);
            await Task.Delay(500);
            if(reader.TableView.VisibleCells.Length==0) throw new Exception("Return to reader failed");
            nav.PopToRootViewController(false);
            var demoSource=Source.Parse("""
                {"bookSourceName":"示例书源","bookSourceUrl":"https://demo.invalid","searchUrl":"/s?q={{key}}",
                 "ruleSearch":{"bookList":"a","name":"text","bookUrl":"href"},
                 "ruleToc":{"chapterList":"a"},"ruleContent":{"content":"article"}}
                """).Single();
            State.Db.SaveSources([demoSource]);
            var discoverNav=(UINavigationController)tabs.ViewControllers![1];
            var discoverPage=(Page)discoverNav.ViewControllers![0];
            discoverPage.Refresh();
            bool foundSourceHeading=false;
            for(int s=0;s<discoverPage.NumberOfSections(discoverPage.TableView);s++) {
                if(discoverPage.GetViewForHeader(discoverPage.TableView,s) is {} hdr &&
                    hdr.IsAccessibilityElement && hdr.AccessibilityLabel=="示例书源" &&
                    hdr.AccessibilityTraits.HasFlag(UIAccessibilityTrait.Header))
                    foundSourceHeading=true;
                for(int i=0;i<discoverPage.RowsInSection(discoverPage.TableView,s);i++) {
                    var c=discoverPage.GetCell(discoverPage.TableView,Foundation.NSIndexPath.FromRowSection(i,s));
                    if(c.AccessibilityLabel is "管理书源" or "从链接导入书源")
                        throw new Exception("Discover should not expose "+c.AccessibilityLabel);
                }
            }
            if(!foundSourceHeading) throw new Exception("Missing native section header for Discover book source");
            var sourcesPage=Screens.Sources();
            nav.PushViewController(sourcesPage,false);
            await Verify("sources");
            bool foundDeleteRotor=false,foundCheckAll=false;
            for(int s=0;s<sourcesPage.NumberOfSections(sourcesPage.TableView);s++) {
                for(int i=0;i<sourcesPage.RowsInSection(sourcesPage.TableView,s);i++) {
                    var cell=sourcesPage.GetCell(sourcesPage.TableView,Foundation.NSIndexPath.FromRowSection(i,s));
                    if(cell.AccessibilityLabel=="检查所有书源可用性") foundCheckAll=true;
                    if(cell.AccessibilityLabel=="示例书源" && cell.AccessibilityCustomActions?.Any(a=>a.Name=="删除书源")==true)
                        foundDeleteRotor=true;
                }
            }
            State.Db.RemoveSource(demoSource.Url);
            if(!foundDeleteRotor) throw new Exception("Missing VoiceOver delete rotor on source row");
            if(!foundCheckAll) throw new Exception("Missing bulk source check action");
            report.Add("Discover native section headings, cleanup, Sources delete rotor and availability check OK");
            nav.PopToRootViewController(false);
            var stressFull=sample with {Id="preview-paging",Chapters=Enumerable.Range(0,1922)
                .Select(i=>new Chapter($"第 {i+1} 章",Enumerable.Repeat(sample.Chapters[0].Paragraphs[0],16).ToArray())).ToArray()};
            State.Db.Save(stressFull);
            var stress=State.Db.Open("preview-paging",false);
            await Screens.EnsureChapter(stress,900,default);
            var longReader=new Reader(stress,900,0);
            nav.PushViewController(longReader,false);
            await Task.Delay(500);
            await longReader.VerifyPaging(()=>Capture("page-forward"));
            State.Db.Delete("preview-paging");
            report.Add("Large book chapter 901, async prior-chapter expansion anchor and bidirectional paging OK");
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
            var current=(Reader)nav.TopViewController!;
            var shelf=(Page)nav.ViewControllers!.First();
            var menu=UIAlertController.Create("阅读操作",null,UIAlertControllerStyle.Alert);
            menu.AddAction(UIAlertAction.Create("取消",UIAlertActionStyle.Cancel,null));
            await current.PresentViewControllerAsync(menu,false);
            string path=Path.Combine(root,"外部导入测试.txt");
            await File.WriteAllTextAsync(path,"第一章 测试\n"+Book.Sample.Chapters[0].Paragraphs[0]);
            using var url=Foundation.NSUrl.FromFilename(path);
            ReaderScene.OpenDocuments(tabs,[url]);
            for(int i=0;i<100 && shelf.ImportResult==null;i++) await Task.Delay(80);
            if(nav.TopViewController!=current || current.PresentedViewController!=menu ||
               !State.Db.Shelf().Any(e=>e.Title=="外部导入测试"))
                throw new Exception("Coordinated import with menu failed: "+shelf.ImportResult);
            await current.DismissViewControllerAsync(false);
            report.Add("Coordinated TXT read with active reader menu OK");
            // A cell issue must fail the suite without discarding the other pages' evidence.
            if(layoutErrors.Count!=0) throw new Exception("Layout checks failed");
            Report("done",string.Join("\n",report));
        } catch(Exception ex) { Report("error",string.Join("\n",layoutErrors.Append(ex.ToString()))); }
    }
}

partial class Reader
{
    internal async Task VerifyReading()
    {
        await LoadSection(1,default);
        if(TableView.NumberOfSections()!=2 || TableView.NumberOfRowsInSection(1)!=book.Chapters[1].Paragraphs.Length)
            throw new Exception("Missing adjacent section");
        Change(1,0);
        if(chapter!=1) throw new Exception("Next chapter failed");
        Change(0,0);
        if(chapter!=0) throw new Exception("Previous chapter failed");
        if(more.Menu==null) throw new Exception("More toolbar button missing expandable menu");
        if(!playButton.AccessibilityTraits.HasFlag(UIAccessibilityTrait.Adjustable) ||
           !forwardButton.AccessibilityTraits.HasFlag(UIAccessibilityTrait.Adjustable))
            throw new Exception("Missing adjustable controls");
        if(!string.IsNullOrEmpty(playButton.AccessibilityValue))
            throw new Exception("Play button should not announce jump distance: "+playButton.AccessibilityValue);
        SetDistance((int)Jump.Sentence);
        forwardButton.AccessibilityIncrement();
        if(Unit!=Jump.Paragraph || forwardButton.AccessibilityValue!="按段落") throw new Exception("Distance adjustment failed");
        if(!string.IsNullOrEmpty(playButton.AccessibilityValue))
            throw new Exception("RefreshDistance leaked value onto play button");
        playButton.AccessibilityIncrement();
        string? afterInc=playButton.AccessibilityValue;
        if(row!=1 || afterInc!="\u200B") throw new Exception("Forward failed");
        playButton.AccessibilityDecrement();
        if(row!=0 || playButton.AccessibilityValue==afterInc || playButton.AccessibilityValue!="\u200B\u200B")
            throw new Exception("Reverse failed or value did not toggle");
        SetDistance(0);
    }
    internal async Task VerifyChoices()
    {
        var player=AudioPlayer.Shared;
        Change(0,0);
        player.SetSleep(10);
        Start(0);
        if(player.SleepMinutes!=10 || !player.SleepLabel.StartsWith("还剩")) throw new Exception("Countdown did not start: "+player.SleepLabel);
        var path=Foundation.NSIndexPath.FromRowSection(1,0);
        RowSelected(TableView,path);
        if(player.Paused || !player.Speaking) throw new Exception("Opening paragraph choices interrupted listening");
        if(PresentedViewController is not UIAlertController {PreferredStyle:UIAlertControllerStyle.ActionSheet} sheet)
            throw new Exception("Paragraph choices are not an action sheet");
        await Task.Delay(600);
        await sheet.DismissViewControllerAsync(false);
        UpdateSpoken();
        if(spoken is not {} mark || mark.Chapter!=0 || mark.End<=mark.Start) throw new Exception("No spoken sentence to highlight");
        StartAt(0,1);
        if(player.Row!=1 || player.SleepMinutes!=10) throw new Exception("Starting at a paragraph lost the place or the countdown");
        long session=player.SessionId;
        player.ApplySpeechSettings();
        await Task.Delay(700);
        if(player.SessionId==session) throw new Exception("New speech settings did not reach the queue");
        Pause();
        player.SetSleep(10);
        if(!player.SleepLabel.Contains("开始朗读后计时")) throw new Exception("A new timer ran while paused");
        Resume();
        if(!player.SleepLabel.StartsWith("还剩")) throw new Exception("Pending timer did not start on resume");
        Stop();
        if(player.SleepMinutes!=0) throw new Exception("Countdown survived the end of the session");
        State.Db.ClearJumps(book.Id);
        JumpTo(new(1,1),JumpKind.Search);
        for(int i=0;i<50 && (chapter!=1 || row!=1);i++) await Task.Delay(100);
        if(chapter!=1 || row!=1 || State.Db.Jumps(book.Id) is not [{Kind:JumpKind.Search,Chapter:1,Row:1},{Kind:JumpKind.Read,Chapter:0}])
            throw new Exception("Jump history does not hold both ends of a jump");
        player.SetSleep(AudioPlayer.ChapterEnd);
        if(player.SleepLabel!="读完本章") throw new Exception("Missing end-of-chapter timer");
        player.SetSleep(0);
        if(spoken!=null) UpdateSpoken();
        if(spoken!=null) throw new Exception("Highlight remained after stopping");
        Change(0,0);
    }
    internal async Task VerifyPaging(Action captureForward)
    {
        for(int i=0;i<30 && !ready.Contains(899);i++) await Task.Delay(50);
        if(!ready.Contains(899)) throw new Exception("Prior chapter did not warm");
        if(!TableView.IndexPathsForVisibleRows!.Any(x=>x.Section==900)) throw new Exception("Prior chapter expansion shifted viewport away from chapter 901");
        // UIKit re-estimates offscreen rows. Measure travel from the chapter, not from book zero.
        double AtPage()=>TableView.ContentOffset.Y+TableView.AdjustedContentInset.Top-TableView.RectForHeaderInSection(900).Y;
        string Status()=>$"chapter={chapter}, row={row}, offset={TableView.ContentOffset.Y}, relative={AtPage()}, active={active}, loading={loading!=null}";
        TableView.LayoutIfNeeded();
        double height=TableView.Bounds.Height-TableView.AdjustedContentInset.Top-TableView.AdjustedContentInset.Bottom;
        var start=AtPage();
        bool advanced=TableView.AccessibilityScroll(UIAccessibilityScrollDirection.Left);
        captureForward();
        var after=AtPage();
        if(!advanced || after-start<height*.45 || chapter<900)
            throw new Exception($"Forward page from {start}: returned {advanced}, {Status()}");
        if(!TableView.AccessibilityScroll(UIAccessibilityScrollDirection.Right) || after-AtPage()<height*.45)
            throw new Exception($"Previous page from {after}: {Status()}");
        var origin=AtPage();
        TurnPage(UIAccessibilityScrollDirection.Left,UI.Animate);
        TurnPage(UIAccessibilityScrollDirection.Left,UI.Animate);
        for(int i=0;i<60 && turning;i++) await Task.Delay(50);
        if(turning || AtPage()-origin<height)
            throw new Exception($"Two quick swipes moved {AtPage()-origin} of a {height} page, turning={turning}, {Status()}");
        Change(899,0);
        if(chapter!=899 || !TableView.IndexPathsForVisibleRows!.Any(x=>x.Section==899)) throw new Exception("Previous chapter position");
        Change(900,0);
        if(chapter!=900 || !TableView.IndexPathsForVisibleRows!.Any(x=>x.Section==900)) throw new Exception("Next chapter position");
    }
    internal async Task VerifySpeechQueue(Action<string> progress)
    {
        var player=AudioPlayer.Shared;
        progress("Seek and stale callback isolation");
        Change(0,0);
        SetDistance((int)Jump.Paragraph);
        Start(0);
        long staleSession=player.SessionId;
        var stale=player.CurrentUtterance??throw new Exception("Empty first queue");
        var announcements=new List<string>();
        UI.ObserveAnnouncement=announcements.Add;
        playButton.AccessibilityIncrement();
        await Task.Delay(100);
        if(player.Row!=1 || player.SessionId==staleSession || player.CurrentUtterance==null || player.CurrentUtterance==stale)
            throw new Exception("Seek did not replace speech queue");
        player.OnSpeechStarted(staleSession,stale);
        player.OnSpeechFinished(staleSession,stale);
        player.OnSpeechCancelled(staleSession,stale);
        if(!player.Speaking || player.Paused || player.Chapter!=0 || player.Row!=1 || player.CurrentUtterance==stale)
            throw new Exception("Old callback changed seek position");
        var beforePause=player.CurrentUtterance!;
        long prior=player.SessionId;
        Pause();
        player.OnSpeechFinished(prior,beforePause);
        await Task.Delay(100);
        if(announcements.Count!=0) throw new Exception("Playing seek issued announcement");
        SetDistance((int)Jump.Chapter);
        playButton.AccessibilityIncrement();
        await Task.Delay(150);
        if(!player.Paused || player.Chapter!=1 || player.Row!=0 || announcements.Count!=1 ||
            announcements[0]!=book.Chapters[1].Title+"。"+ReadingNavigation.SentenceAt(book.Chapters[1].Paragraphs[0],0))
            throw new Exception("Paused chapter jump should announce the title and destination sentence once");
        UI.ObserveAnnouncement=null;
        SetDistance((int)Jump.Paragraph);
        playButton.AccessibilityIncrement();
        await Task.Delay(100);
        Resume();
        if(!player.Speaking || player.Paused || player.Row!=1 || player.CurrentUtterance==beforePause) throw new Exception("Pause resumed stale queue");
        Stop();
        SetDistance(0);
        Change(0,0);
        int saved=Screens.SpeechPercent;
        try {
            State.Prefs.SetInt(100,"speechPercent");
            player.SpokenRows=[];
            Start(0);
            var start=Environment.TickCount64;
            int previous=-1;
            while(player.Speaking && Environment.TickCount64-start<60000) {
                if(previous!=player.SpokenRows.Count) {
                    previous=player.SpokenRows.Count;
                    progress($"Started {string.Join(",",player.SpokenRows)} at {Environment.TickCount64-start} ms");
                }
                await Task.Delay(100);
            }
            var expected=book.Chapters.SelectMany((part,c)=>part.Paragraphs.Select((_,r)=>(c,r)));
            if(player.Speaking || !player.SpokenRows.SequenceEqual(expected) || player.Chapter!=1 || player.Row!=2)
                throw new Exception($"Speech callbacks {string.Join(",",player.SpokenRows)}, active={player.Speaking}, current={player.Chapter}/{player.Row}, queued={player.QueueCount}");
        } finally {
            player.SpokenRows=null;
            State.Prefs.SetInt(saved,"speechPercent");
            Stop();
            Change(0,0);
        }
    }
    internal void VerifyInterruptions()
    {
        var player=AudioPlayer.Shared;
        var remote=MediaPlayer.MPRemoteCommandCenter.Shared;
        SetDistance((int)Jump.Seconds15);
        if(!remote.SkipForwardCommand.Enabled || remote.NextTrackCommand.Enabled)
            throw new Exception("Timed mode left track commands enabled");
        SetDistance((int)Jump.Paragraph);
        if(remote.SkipForwardCommand.Enabled || !remote.NextTrackCommand.Enabled)
            throw new Exception("Logical mode did not swap to track commands");
        SetDistance((int)Jump.Seconds15);
        var before=player.CurrentUtterance;
        int position=player.Row;
        player.HandleInterruption(true,false);
        if(!player.Paused || !player.NeedsRestart) throw new Exception("Interruption did not invalidate speech");
        player.HandleInterruption(false,true);
        if(player.Paused || player.CurrentUtterance==null || player.CurrentUtterance==before || player.Row!=position)
            throw new Exception("Did not restart the same paragraph");
        player.HandleInterruption(true,false);
        player.HandleInterruption(false,false);
        if(!player.Paused) throw new Exception("Resumed without system hint");
        player.HandleInterruption(true,false);
        player.HandleInterruption(false,true);
        if(!player.Paused) throw new Exception("Unexpected automatic resume from pause");
        Resume();
        Pause();
        player.HandleInterruption(true,false);
        player.HandleInterruption(false,true);
        if(!player.Paused) throw new Exception("Overrode user pause");
        var commands=player.ActiveCommands;
        Stop();
        if(commands.Length!=8 || commands.Any(x=>x.Enabled) || player.ActiveCommands.Length!=0)
            throw new Exception("Remote controls left active");
    }
}
#endif
