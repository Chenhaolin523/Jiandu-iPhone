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
            var rootPage=(Page)nav.TopViewController!;
            var list=rootPage.TableView;
            int lastSection=(int)list.NumberOfSections()-1;
            var bookPath=Foundation.NSIndexPath.FromRowSection((int)list.NumberOfRowsInSection(lastSection)-1,lastSection);
            var entry=rootPage.GetCell(list,bookPath);
            if(entry.AccessibilityCustomActions?.Any(a=>a.Name=="从书架移除")!=true ||
                rootPage.GetContextMenuConfiguration(list,bookPath,CoreGraphics.CGPoint.Empty)==null)
                throw new Exception("Missing shelf actions");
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
            if(first.AccessibilityCustomActions is not {Length:>=3} || reader.ToolbarItems is not {Length:>=2})
                throw new Exception("Missing reader controls");
            await reader.VerifyReading();
            report.Add("Continuous chapter sections, previous chapter and adjustable buttons OK");
            if(!reader.AccessibilityPerformMagicTap()) throw new Exception("Reader Magic Tap failed");
            await Task.Delay(250);
            if(!reader.ToolbarItems!.Any(item=>item.CustomView?.AccessibilityLabel=="暂停")) throw new Exception("Failed to start speech");
            if(!reader.TableView.AccessibilityPerformMagicTap()) throw new Exception("Table Magic Tap pause failed");
            if(!reader.ToolbarItems!.Any(item=>item.CustomView?.AccessibilityLabel=="继续")) throw new Exception("Failed to pause");
            if(!reader.AccessibilityPerformMagicTap()) throw new Exception("Reader Magic Tap resume failed");
            if(!reader.ToolbarItems!.Any(item=>item.CustomView?.AccessibilityLabel=="暂停")) throw new Exception("Failed to resume");
            report.Add("Magic Tap responder-chain start/pause/resume controls OK");
            reader.VerifyInterruptions();
            report.Add("Interruption restart, no unsolicited resume and remote control cleanup OK");
            Report("speech-start",string.Join("\n",report));
            await reader.VerifySpeechQueue(progress=>Report("speech-progress",progress));
            report.Add("Silent playback seek and single title plus sentence on paused chapter jump OK");
            report.Add("Six sample paragraphs across two chapters, stale callbacks after seek and pause OK");
            Report("speech-done",string.Join("\n",report));
            var prefs=Screens.Preferences();
            nav.PushViewController(prefs,false);
            await Verify("settings");
            var speedPath=Foundation.NSIndexPath.FromRowSection(3,0);
            var speedCell=prefs.TableView.CellAt(speedPath) ?? prefs.GetCell(prefs.TableView,speedPath);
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
                if(discoverPage.TitleForHeader(discoverPage.TableView,s)=="示例书源" &&
                    discoverPage.GetViewForHeader(discoverPage.TableView,s) is {} hdr &&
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
            await longReader.VerifyPaging();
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
            Report("done",string.Join("\n",report));
        } catch(Exception ex) { Report("error",ex.ToString()); }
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
        if(!playButton.AccessibilityTraits.HasFlag(UIAccessibilityTrait.Adjustable) ||
           !distanceButton.AccessibilityTraits.HasFlag(UIAccessibilityTrait.Adjustable))
            throw new Exception("Missing adjustable controls");
        if(!string.IsNullOrEmpty(playButton.AccessibilityValue))
            throw new Exception("Play button should not announce jump distance: "+playButton.AccessibilityValue);
        SetDistance((int)Jump.Sentence);
        distanceButton.AccessibilityIncrement();
        if(Unit!=Jump.Paragraph || distanceButton.AccessibilityValue!="按段落") throw new Exception("Distance adjustment failed");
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
    internal async Task VerifyPaging()
    {
        for(int i=0;i<30 && !ready.Contains(899);i++) await Task.Delay(50);
        if(!ready.Contains(899)) throw new Exception("Prior chapter did not warm");
        if(!TableView.IndexPathsForVisibleRows!.Any(x=>x.Section==900)) throw new Exception("Prior chapter expansion shifted viewport away from chapter 901");
        var start=TableView.ContentOffset.Y;
        if(!TableView.AccessibilityScroll(UIAccessibilityScrollDirection.Left) || TableView.ContentOffset.Y<=start)
            throw new Exception("Forward page");
        var after=TableView.ContentOffset.Y;
        if(!TableView.AccessibilityScroll(UIAccessibilityScrollDirection.Right) || TableView.ContentOffset.Y>=after)
            throw new Exception("Previous page");
        Change(899,0);
        if(chapter!=899 || !TableView.IndexPathsForVisibleRows!.Any(x=>x.Section==899)) throw new Exception("Previous chapter position");
        Change(900,0);
        if(chapter!=900 || !TableView.IndexPathsForVisibleRows!.Any(x=>x.Section==900)) throw new Exception("Next chapter position");
    }
    List<(int Chapter,int Row)>? spokenRows;
    internal async Task VerifySpeechQueue(Action<string> progress)
    {
        progress("Seek and stale callback isolation");
        Change(0,0);
        SetDistance((int)Jump.Paragraph);
        Start(0);
        long staleSession=speechSession;
        var stale=current??throw new Exception("Empty first queue");
        var announcements=new List<string>();
        UI.ObserveAnnouncement=announcements.Add;
        playButton.AccessibilityIncrement();
        if(row!=1 || speechSession==staleSession || current==null || current==stale)
            throw new Exception("Seek did not replace speech queue");
        OnSpeechStarted(staleSession,stale);
        OnSpeechFinished(staleSession,stale);
        OnSpeechCancelled(staleSession,stale);
        if(!speaking || paused || chapter!=0 || row!=1 || current==stale)
            throw new Exception("Old callback changed seek position");
        var beforePause=current!;
        long prior=speechSession;
        Pause();
        OnSpeechFinished(prior,beforePause);
        await Task.Delay(100);
        if(announcements.Count!=0) throw new Exception("Playing seek issued announcement");
        SetDistance((int)Jump.Chapter);
        playButton.AccessibilityIncrement();
        await Task.Delay(150);
        if(!paused || chapter!=1 || row!=0 || announcements.Count!=1 ||
            announcements[0]!=book.Chapters[1].Title+"。"+ReadingNavigation.SentenceAt(book.Chapters[1].Paragraphs[0],0))
            throw new Exception("Paused chapter jump should announce the title and destination sentence once");
        UI.ObserveAnnouncement=null;
        SetDistance((int)Jump.Paragraph);
        playButton.AccessibilityIncrement();
        Resume();
        if(!speaking || paused || row!=1 || current==beforePause) throw new Exception("Pause resumed stale queue");
        Stop();
        SetDistance(0);
        Change(0,0);
        int saved=Screens.SpeechPercent;
        try {
            State.Prefs.SetInt(100,"speechPercent");
            spokenRows=[];
            Start(0);
            var start=Environment.TickCount64;
            int previous=-1;
            while(speaking && Environment.TickCount64-start<60000) {
                if(previous!=spokenRows.Count) {
                    previous=spokenRows.Count;
                    progress($"Started {string.Join(",",spokenRows)} at {Environment.TickCount64-start} ms");
                }
                await Task.Delay(100);
            }
            var expected=book.Chapters.SelectMany((part,c)=>part.Paragraphs.Select((_,r)=>(c,r)));
            if(speaking || !spokenRows.SequenceEqual(expected) || chapter!=1 || row!=2)
                throw new Exception($"Speech callbacks {string.Join(",",spokenRows)}, active={speaking}, current={chapter}/{row}, queued={queue.Count}");
        } finally {
            spokenRows=null;
            State.Prefs.SetInt(saved,"speechPercent");
            Stop();
            Change(0,0);
        }
    }
    internal void VerifyInterruptions()
    {
        var remote=MediaPlayer.MPRemoteCommandCenter.Shared;
        SetDistance((int)Jump.Seconds15);
        if(!remote.SkipForwardCommand.Enabled || remote.NextTrackCommand.Enabled)
            throw new Exception("Timed mode left track commands enabled");
        SetDistance((int)Jump.Paragraph);
        if(remote.SkipForwardCommand.Enabled || !remote.NextTrackCommand.Enabled)
            throw new Exception("Logical mode did not swap to track commands");
        SetDistance((int)Jump.Seconds15);
        var before=current;
        int position=row;
        HandleInterruption(true,false);
        if(!paused || !needsRestart) throw new Exception("Interruption did not invalidate speech");
        HandleInterruption(false,true);
        if(paused || current==null || current==before || row!=position)
            throw new Exception("Did not restart the same paragraph");
        HandleInterruption(true,false);
        HandleInterruption(false,false);
        if(!paused) throw new Exception("Resumed without system hint");
        HandleInterruption(true,false);
        HandleInterruption(false,true);
        if(!paused) throw new Exception("Unexpected automatic resume from pause");
        Resume();
        Pause();
        HandleInterruption(true,false);
        HandleInterruption(false,true);
        if(!paused) throw new Exception("Overrode user pause");
        var commands=controls.Select(x=>x.Command).ToArray();
        Stop();
        if(commands.Length!=8 || commands.Any(x=>x.Enabled) || controls.Count!=0)
            throw new Exception("Remote controls left active");
    }
}
#endif