using Foundation;
using UIKit;
using UniformTypeIdentifiers;

static class UI
{
    // The exit must remain reachable after dismissing the keyboard or scrolling the results.
    public static void ConfigureSearch(UINavigationItem item,UISearchBar bar,Action cancel)
    {
        item.HidesBackButton=true;
        item.BackButtonTitle="搜索";
        item.LargeTitleDisplayMode=UINavigationItemLargeTitleDisplayMode.Never;
        item.TitleView=bar;
        item.RightBarButtonItem=new UIBarButtonItem(UIBarButtonSystemItem.Cancel,(_,_)=>cancel());
    }
    public static UIFont BodyFont => UIFont.PreferredBody ?? UIFont.SystemFontOfSize(17)!;
    public static bool Large => BodyFont.PointSize >= 26;
    public static void Layout(UITableView table)
    {
        table.RowHeight=UITableView.AutomaticDimension;
        table.EstimatedRowHeight=Large?132:72;
        table.SectionHeaderHeight=UITableView.AutomaticDimension;
        table.EstimatedSectionHeaderHeight=44;
        table.SectionHeaderTopPadding=8;
        table.InsetsContentViewsToSafeArea=true;
        table.CellLayoutMarginsFollowReadableWidth=true;
        table.ContentInsetAdjustmentBehavior=UIScrollViewContentInsetAdjustmentBehavior.Always;
    }
    public static bool Animate => !UIAccessibility.IsReduceMotionEnabled;
#if READBOX_PREVIEW
    internal static Action<string>? ObserveAnnouncement;
#endif
    public static void Say(string text,bool queue=false)
    {
#if READBOX_PREVIEW
        ObserveAnnouncement?.Invoke(text);
#endif
        if(queue && text.Length>0) {
            using var announcement=new NSMutableAttributedString(text);
            announcement.AddAttribute(UIView.SpeechAttributeQueueAnnouncement,NSNumber.FromBoolean(true),new NSRange(0,text.Length));
            UIAccessibility.PostNotification(UIAccessibilityPostNotification.Announcement,announcement);
        } else UIAccessibility.PostNotification(UIAccessibilityPostNotification.Announcement,new NSString(text));
    }
    public static void Haptic()
    {
        if(UIApplication.SharedApplication.ApplicationState!=UIApplicationState.Active) return;
#pragma warning disable CA1422
        using var feedback=new UIImpactFeedbackGenerator(UIImpactFeedbackStyle.Light);
        feedback.ImpactOccurred();
#pragma warning restore CA1422
    }
    // Crisp double-tap "tick-tock" feedback for completed actions (search done, add to shelf, delete book/source).
    public static void SuccessHaptic()
    {
        if(UIApplication.SharedApplication.ApplicationState!=UIApplicationState.Active) return;
#pragma warning disable CA1422
        using var feedback=new UINotificationFeedbackGenerator();
        feedback.Prepare();
        feedback.NotificationOccurred(UINotificationFeedbackType.Success);
#pragma warning restore CA1422
    }
    public static void Push(this UIViewController owner,UIViewController next)
    {
        if (owner.NavigationController is { } nav) nav.PushViewController(next,Animate);
    }
    public static void Notice(this UIViewController owner,string title,string? text=null)
    {
        if (owner.IsViewLoaded && owner.View?.Window != null && owner.PresentedViewController == null) {
            var alert = UIAlertController.Create(title,text,UIAlertControllerStyle.Alert);
            alert.AddAction(UIAlertAction.Create("好",UIAlertActionStyle.Default,null));
            owner.PresentViewController(alert,Animate,null);
        }
    }
    public static void Ask(this UIViewController owner,string title,string message,string yes,Action accept,bool destructive=false)
    {
        var alert = UIAlertController.Create(title,message,UIAlertControllerStyle.Alert);
        alert.AddAction(UIAlertAction.Create("取消",UIAlertActionStyle.Cancel,null));
        alert.AddAction(UIAlertAction.Create(yes,destructive? UIAlertActionStyle.Destructive:UIAlertActionStyle.Default,
            _=>owner.BeginInvokeOnMainThread(()=> { try { accept(); } catch(Exception ex) { owner.Notice("未完成操作",ex.Message); } })));
        owner.PresentViewController(alert,Animate,null);
    }
    public static void Input(this UIViewController owner,string title,string label,string value,Action<string> save,bool secret=false)
    {
        var alert = UIAlertController.Create(title,label,UIAlertControllerStyle.Alert);
        alert.AddTextField(f=> {
            f.Text=value; f.AccessibilityLabel=title; f.SecureTextEntry=secret;
            f.AutocorrectionType=UITextAutocorrectionType.No; f.AutocapitalizationType=UITextAutocapitalizationType.None;
        });
        alert.AddAction(UIAlertAction.Create("取消",UIAlertActionStyle.Cancel,null));
        alert.AddAction(UIAlertAction.Create("确定",UIAlertActionStyle.Default,_=> {
            string text = alert.TextFields![0].Text ?? "";
            owner.BeginInvokeOnMainThread(()=> {
                try { save(secret?text:text.Trim()); } catch(Exception ex) { owner.Notice("未能保存",ex.Message); }
            });
        }));
        owner.PresentViewController(alert,Animate,null);
    }
    public static void ScrollToStart(UITableView table)
    {
        table.LayoutIfNeeded();
        table.SetContentOffset(new CoreGraphics.CGPoint(0,-table.AdjustedContentInset.Top),false);
    }
    public static void DeleteHistoryTerm(UIViewController owner,string scope,string term,Action refresh)
    {
        try {
            bool removed=State.Db.DeleteSearchHistory(scope,term);
            if(removed) SuccessHaptic();
            refresh();
            if(removed) Say("已删除搜索记录");
        } catch(Exception ex) { owner.Notice("未能删除搜索记录",ex.Message); }
    }
    public static void Focus(UITableView table,int index,int section=0)
    {
        if(section<0 || section>=table.NumberOfSections() || index<0 || index>=table.NumberOfRowsInSection(section)) return;
        var path = NSIndexPath.FromRowSection(index,section);
        table.ScrollToRow(path,UITableViewScrollPosition.Top,false);
        table.LayoutIfNeeded();
        if (UIAccessibility.IsVoiceOverRunning && table.CellAt(path) is { } cell)
            UIAccessibility.PostNotification(UIAccessibilityPostNotification.LayoutChanged,cell);
    }
    static readonly UIColor detailColor=UIColor.FromDynamicProvider(traits=>
        traits.AccessibilityContrast==UIAccessibilityContrast.High ? UIColor.Label :
        traits.UserInterfaceStyle==UIUserInterfaceStyle.Dark ? UIColor.FromRGB(199,199,204) : UIColor.FromRGB(88,88,94));
    public static UIListContentConfiguration Text(string title,string? detail=null)
    {
        var content = UIListContentConfiguration.SubtitleCellConfiguration;
        content.Text=title;
        content.TextProperties.Font=BodyFont;
        content.TextProperties.NumberOfLines=0;
        content.TextProperties.LineBreakMode=UILineBreakMode.WordWrap;
        content.TextProperties.AdjustsFontForContentSizeCategory=true;
        content.SecondaryText=detail;
        content.SecondaryTextProperties.Font=UIFont.PreferredSubheadline ?? BodyFont;
        content.SecondaryTextProperties.NumberOfLines=0;
        content.SecondaryTextProperties.LineBreakMode=UILineBreakMode.WordWrap;
        content.TextToSecondaryTextVerticalPadding=Large?10:5;
        content.SecondaryTextProperties.AdjustsFontForContentSizeCategory=true;
        content.SecondaryTextProperties.Color=detailColor;
        int inset=Large?10:16;
        content.DirectionalLayoutMargins=new NSDirectionalEdgeInsets(14,inset,14,inset);
        return content;
    }
    // UIKit retains the rotor. Keep the controller and its book out of the retained callback.
    public static void InstallHeadingRotor<T>(T owner,Func<T,int,bool> hasHeading) where T:UITableViewController
    {
        var weak=new WeakReference<T>(owner);
        var rotor=new UIAccessibilityCustomRotor(UIAccessibilityCustomSystemRotorType.Heading,predicate=>{
            if(!weak.TryGetTarget(out var page) || page.ViewIfLoaded?.Window==null) return null!;
            var table=page.TableView;
            int total=(int)table.NumberOfSections();
            if(total==0) return null!;
            int step=predicate.SearchDirection==UIAccessibilityCustomRotorDirection.Next?1:-1;
            int chosen=step>0?0:total-1;
            var current=predicate.CurrentItem?.TargetElement as UIView;
            if(current!=null && current.IsDescendantOfView(table)) {
                for(UIView? view=current;view!=null && view!=table;view=view.Superview) {
                    if(view is UITableViewHeaderFooterView header && header.Tag>=0 && header.Tag<total) {
                        chosen=(int)header.Tag+step;
                        break;
                    }
                    if(view is UITableViewCell cell && table.IndexPathForCell(cell) is {} path) {
                        chosen=path.Section+(step>0?1:0);
                        break;
                    }
                }
            } else if(current?.Window!=null && current.Window==table.Window) {
                var frame=current.ConvertRectToView(current.Bounds,table);
                var midpoint=frame.Y+frame.Height/2;
                if((step<0 && midpoint<table.Bounds.Y+table.AdjustedContentInset.Top) ||
                   (step>0 && midpoint>table.Bounds.Y+table.Bounds.Height-table.AdjustedContentInset.Bottom))
                    return null!;
            }
            while(chosen>=0 && chosen<total && !hasHeading(page,chosen)) chosen+=step;
            if(chosen<0 || chosen>=total) return null!;

            // Resolve estimated section heights before returning the actual, visible UIKit element.
            var inset=table.AdjustedContentInset;
            for(int i=0;i<3;i++) {
                var h=table.GetHeaderView(chosen);
                var rect=table.RectForHeaderInSection(chosen);
                var y=rect.Y-table.ContentOffset.Y;
                bool visible=y>=inset.Top-1 && y+rect.Height<=table.Bounds.Height-inset.Bottom+1;
                if(h!=null && h.Tag==chosen && h.Window!=null && (visible || i==2)) {
                    UIView element=h is SearchHistoryHeaderView history ? history.TitleElement : h;
                    if(!element.IsAccessibilityElement || string.IsNullOrWhiteSpace(element.AccessibilityLabel)) return null!;
                    return new UIAccessibilityCustomRotorItemResult(element,null);
                }
                if(i==2) break;
                var limit=Math.Max(-inset.Top,table.ContentSize.Height-table.Bounds.Height+inset.Bottom);
                var offset=Math.Clamp(rect.Y-inset.Top,-inset.Top,limit);
                table.SetContentOffset(new CoreGraphics.CGPoint(table.ContentOffset.X,offset),false);
                table.LayoutIfNeeded();
            }
            return null!;
        });
        owner.TableView.SetAccessibilityCustomRotors([rotor]);
    }
}

sealed class SectionHeaderView : UITableViewHeaderFooterView
{
    readonly UILabel label=new() {
        Lines=0,
        LineBreakMode=UILineBreakMode.WordWrap,
        AdjustsFontForContentSizeCategory=true,
        TextColor=UIColor.Label,
        IsAccessibilityElement=false,
        TranslatesAutoresizingMaskIntoConstraints=false
    };
    public int SectionIndex {get;private set;}=-1;
    public SectionHeaderView(NSString reuse) : base(reuse)
    {
        IsAccessibilityElement=true;
        AccessibilityTraits=UIAccessibilityTrait.Header;
        ContentView.IsAccessibilityElement=false;
        ContentView.AccessibilityElementsHidden=true;
        ContentView.AddSubview(label);
        var g=ContentView.LayoutMarginsGuide;
        NSLayoutConstraint.ActivateConstraints([
            label.LeadingAnchor.ConstraintEqualTo(g.LeadingAnchor),
            label.TrailingAnchor.ConstraintEqualTo(g.TrailingAnchor),
            label.TopAnchor.ConstraintEqualTo(ContentView.TopAnchor,14),
            label.BottomAnchor.ConstraintEqualTo(ContentView.BottomAnchor,-8)
        ]);
    }
    public void Configure(string title,string identifier,int section=-1)
    {
        SectionIndex=section;
        Tag=section;
        var font=UIFont.PreferredTitle3 ?? UI.BodyFont;
        if(font.FontDescriptor.CreateWithTraits(UIFontDescriptorSymbolicTraits.Bold) is {} bold &&
            UIFont.FromDescriptor(bold,0) is {} weighted)
            font=weighted;
        label.Font=font;
        label.Text=title;
        IsAccessibilityElement=true;
        AccessibilityTraits=UIAccessibilityTrait.Header;
        AccessibilityLabel=title;
        AccessibilityIdentifier=identifier;
        ContentView.IsAccessibilityElement=false;
        ContentView.AccessibilityElementsHidden=true;
    }
    public override void PrepareForReuse()
    {
        base.PrepareForReuse();
        SectionIndex=-1;
        Tag=-1;
        label.Text=null;
        AccessibilityLabel=null;
        IsAccessibilityElement=true;
        AccessibilityTraits=UIAccessibilityTrait.Header;
        ContentView.IsAccessibilityElement=false;
        ContentView.AccessibilityElementsHidden=true;
    }
}

sealed class SearchHistoryHeaderView : UITableViewHeaderFooterView
{
    readonly UILabel titleLabel=new() {
        Text="搜索历史",
        Lines=0,
        AdjustsFontForContentSizeCategory=true,
        TextColor=UIColor.Label,
        IsAccessibilityElement=true,
        AccessibilityTraits=UIAccessibilityTrait.Header,
        AccessibilityLabel="搜索历史",
        TranslatesAutoresizingMaskIntoConstraints=false
    };
    readonly UIButton clearButton=new(UIButtonType.System) {
        TranslatesAutoresizingMaskIntoConstraints=false
    };
    Action? onClear;
    public int SectionIndex {get;private set;}=-1;
    public UILabel TitleElement => titleLabel;

    public SearchHistoryHeaderView(NSString reuse) : base(reuse)
    {
        IsAccessibilityElement=false;
        ContentView.IsAccessibilityElement=false;
        var font=UIFont.PreferredTitle3 ?? UI.BodyFont;
        if(font.FontDescriptor.CreateWithTraits(UIFontDescriptorSymbolicTraits.Bold) is {} bold &&
            UIFont.FromDescriptor(bold,0) is {} weighted)
            font=weighted;
        titleLabel.Font=font;

        clearButton.SetTitle("清空",UIControlState.Normal);
        clearButton.TitleLabel!.Font=UIFont.PreferredSubheadline ?? UI.BodyFont;
        clearButton.TitleLabel.AdjustsFontForContentSizeCategory=true;
        clearButton.IsAccessibilityElement=true;
        clearButton.AccessibilityLabel="清空搜索历史";
        clearButton.AccessibilityIdentifier="search.history.clear";
        clearButton.TouchUpInside+=(_,_)=>onClear?.Invoke();

        ContentView.AddSubview(titleLabel);
        ContentView.AddSubview(clearButton);
        var g=ContentView.LayoutMarginsGuide;
        NSLayoutConstraint.ActivateConstraints([
            ContentView.HeightAnchor.ConstraintGreaterThanOrEqualTo(48),
            titleLabel.LeadingAnchor.ConstraintEqualTo(g.LeadingAnchor),
            titleLabel.TrailingAnchor.ConstraintLessThanOrEqualTo(clearButton.LeadingAnchor,-8),
            titleLabel.TopAnchor.ConstraintEqualTo(ContentView.TopAnchor,8),
            titleLabel.BottomAnchor.ConstraintEqualTo(ContentView.BottomAnchor,-8),
            clearButton.TrailingAnchor.ConstraintEqualTo(g.TrailingAnchor),
            clearButton.CenterYAnchor.ConstraintEqualTo(titleLabel.CenterYAnchor),
            clearButton.WidthAnchor.ConstraintGreaterThanOrEqualTo(44),
            clearButton.HeightAnchor.ConstraintGreaterThanOrEqualTo(44)
        ]);
        clearButton.SetContentHuggingPriority(1000,UILayoutConstraintAxis.Horizontal);
        clearButton.SetContentCompressionResistancePriority(1000,UILayoutConstraintAxis.Horizontal);
    }
    public void Configure(int section,Action clearAction)
    {
        SectionIndex=section;
        Tag=section;
        onClear=clearAction;
        titleLabel.Text="搜索历史";
        titleLabel.IsAccessibilityElement=true;
        titleLabel.AccessibilityTraits=UIAccessibilityTrait.Header;
        titleLabel.AccessibilityLabel="搜索历史";
        titleLabel.AccessibilityIdentifier="search.history.header";
    }
    public override void PrepareForReuse()
    {
        base.PrepareForReuse();
        onClear=null;
        SectionIndex=-1;
        Tag=-1;
        titleLabel.IsAccessibilityElement=true;
        titleLabel.AccessibilityTraits=UIAccessibilityTrait.Header;
    }
}

sealed class MenuCell : UITableViewCell
{
    readonly UILabel nameLabel=new() {
        Font=UI.BodyFont,AdjustsFontForContentSizeCategory=true,Lines=0,IsAccessibilityElement=false
    };
    readonly UILabel choiceLabel=new() {
        Font=UIFont.PreferredSubheadline ?? UI.BodyFont,TextColor=UIColor.SecondaryLabel,
        AdjustsFontForContentSizeCategory=true,Lines=0,IsAccessibilityElement=false
    };
    readonly UIButton trigger=new(UIButtonType.Custom) {
        ShowsMenuAsPrimaryAction=true,
        BackgroundColor=UIColor.Clear,
        TranslatesAutoresizingMaskIntoConstraints=false
    };
    readonly UIImageView chevron=new(UIImage.GetSystemImage("chevron.up.chevron.down")) {
        TintColor=UIColor.TertiaryLabel,
        IsAccessibilityElement=false
    };
    public MenuCell(UITableViewCellStyle style,string reuse) : base(style,reuse)
    {
        SelectionStyle=UITableViewCellSelectionStyle.None;
        IsAccessibilityElement=false;
        chevron.SizeToFit();
        var labels=new UIStackView([nameLabel,choiceLabel]) {
            Axis=UILayoutConstraintAxis.Vertical,Spacing=5,UserInteractionEnabled=false,
            TranslatesAutoresizingMaskIntoConstraints=false
        };
        ContentView.AddSubview(labels);
        ContentView.AddSubview(trigger);
        var margins=ContentView.LayoutMarginsGuide;
        NSLayoutConstraint.ActivateConstraints([
            labels.LeadingAnchor.ConstraintEqualTo(margins.LeadingAnchor),
            labels.TrailingAnchor.ConstraintEqualTo(margins.TrailingAnchor),
            labels.TopAnchor.ConstraintEqualTo(margins.TopAnchor),
            labels.BottomAnchor.ConstraintEqualTo(margins.BottomAnchor),
            trigger.HeightAnchor.ConstraintGreaterThanOrEqualTo(44),
            trigger.LeadingAnchor.ConstraintEqualTo(ContentView.LeadingAnchor),
            trigger.TrailingAnchor.ConstraintEqualTo(ContentView.TrailingAnchor),
            trigger.TopAnchor.ConstraintEqualTo(ContentView.TopAnchor),
            trigger.BottomAnchor.ConstraintEqualTo(ContentView.BottomAnchor)
        ]);
    }
    public void Configure(string title,string[] options,int selected,Action<int> choose,string identifier)
    {
        string value=options[Math.Clamp(selected,0,options.Length-1)];
        nameLabel.Text=title;
        choiceLabel.Text=value;
        AccessoryView=UI.Large?null:chevron;
        Accessory=UITableViewCellAccessory.None;
        var actions=options.Select((label,i)=>{
            var act=UIAction.Create(label,null,null,_=>choose(i));
            act.State=i==selected?UIMenuElementState.On:UIMenuElementState.Off;
            return act;
        }).ToArray();
        trigger.Menu=UIMenu.Create(title,actions);
        trigger.IsAccessibilityElement=true;
        trigger.AccessibilityTraits=UIAccessibilityTrait.Button;
        trigger.AccessibilityLabel=title;
        trigger.AccessibilityValue=value;
        trigger.AccessibilityHint="轻点弹出选项菜单";
        trigger.AccessibilityIdentifier=identifier;
        ContentView.BringSubviewToFront(trigger);
    }
}

sealed class AdjustableCell(UITableViewCellStyle style,string reuse) : UITableViewCell(style,reuse)
{
    public Func<bool,string?>? Adjust;
    void Apply(bool forward)
    {
        if(Adjust?.Invoke(forward) is not string value) return;
        if(ContentConfiguration is UIListContentConfiguration config) {
            config.SecondaryText=value;
            ContentConfiguration=config;
        }
        AccessibilityValue=value;
    }
    public override void AccessibilityIncrement()=>Apply(true);
    public override void AccessibilityDecrement()=>Apply(false);
}

class Page : UITableViewController
{
    public record Option(string Label,Action Run,bool Destructive=false);
    public record MenuChoice(string[] Options,int Selected,Action<int> Choose);
    record Item(string Name,Action? Run,string? Detail,byte[]? Cover,bool Selected,Option[]? Options=null,string? Symbol=null,Func<bool,string?>? Adjust=null,string? Hint=null,bool Loading=false,MenuChoice? Menu=null,string? BookKey=null,bool Destructive=false);
    sealed class Section(string? title)
    {
        public string? Title {get;}=title;
        public List<Item> Items {get;}=[];
    }
    readonly List<Section> sections=[];
    readonly Action<Page> build;
    CancellationTokenSource? busy;
    NSObject? fontObserver,localeObserver,timeObserver,activeObserver;
    readonly bool showsLocalTime;
    (string Name,string? Detail,int Section,int Row)? returnTarget;
    (int Section,int Row)? initialTarget;
    public (string Summary,string Detail)? ImportResult {get;set;}
    public bool HasRows => sections.Any(s=>s.Items.Count>0);
    public Page(string title,Action<Page> contents,bool showsLocalTime=false) : base(UITableViewStyle.InsetGrouped)
    {
        this.showsLocalTime=showsLocalTime;
        Title=title;
        build=contents;
        // Let UIKit use each screen's own Title for the child page's back button (e.g. "书架，返回按钮", "设置，返回按钮").
    }
    public Page FocusRowOnOpen(int row,int section=0)
    {
        initialTarget=(section,row);
        return this;
    }
    public void Add(string name,Action? run=null,string? detail=null,byte[]? cover=null,bool selected=false,Option[]? options=null,string? symbol=null,Func<bool,string?>? adjust=null,string? hint=null,bool loading=false,string? bookKey=null,bool destructive=false)
    {
        if(sections.Count==0) sections.Add(new Section(null));
        sections[^1].Items.Add(new(name,run,detail,cover,selected,options,symbol,adjust,hint,loading,BookKey:bookKey,Destructive:destructive));
    }
    public void Menu(string name,string[] options,int selected,Action<int> choose)
    {
        if(sections.Count==0) sections.Add(new Section(null));
        string current=options[Math.Clamp(selected,0,options.Length-1)];
        sections[^1].Items.Add(new(name,null,current,null,false,Menu:new(options,selected,choose)));
    }
    public void Header(string name) => sections.Add(new Section(name));
    public void UpdateStatus(string status) { if(busy!=null) NavigationItem.Prompt=status; }
    public void FocusFirst()
    {
        for(int s=0;s<sections.Count;s++) {
            if(sections[s].Items.Count>0) { UI.Focus(TableView,0,s); return; }
        }
    }
    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        UI.InstallHeadingRotor(this,static (page,s)=>!string.IsNullOrEmpty(page.sections[s].Title));
    }
    public override void ViewWillAppear(bool animated)
    {
        base.ViewWillAppear(animated);
        NavigationController?.SetToolbarHidden(true,false);
        UI.Layout(TableView);
        fontObserver?.Dispose();
        fontObserver=UIApplication.Notifications.ObserveContentSizeCategoryChanged((_,_)=>{
            var first=TableView.IndexPathsForVisibleRows?.FirstOrDefault();
            UI.Layout(TableView);
            TableView.ReloadData();
            if(first!=null && first.Section<sections.Count && first.Row<sections[first.Section].Items.Count)
                TableView.ScrollToRow(first,UITableViewScrollPosition.Top,false);
        });
        if(showsLocalTime) {
            void UpdateTimes()=>BeginInvokeOnMainThread(()=>{
                if(ViewIfLoaded?.Window!=null && NavigationController?.TopViewController==this) Refresh();
            });
            localeObserver??=NSLocale.Notifications.ObserveCurrentLocaleDidChange((_,_)=>UpdateTimes());
            timeObserver??=UIApplication.Notifications.ObserveSignificantTimeChange((_,_)=>UpdateTimes());
            activeObserver??=UIApplication.Notifications.ObserveWillEnterForeground((_,_)=>UpdateTimes());
        }
        Refresh();
    }
    public override void ViewDidAppear(bool animated)
    {
        base.ViewDidAppear(animated);
        if(initialTarget is { } initial) {
            initialTarget=null;
            if(initial.Section>=0 && initial.Section<sections.Count &&
               initial.Row>=0 && initial.Row<sections[initial.Section].Items.Count) {
                var path=NSIndexPath.FromRowSection(initial.Row,initial.Section);
                TableView.ScrollToRow(path,UITableViewScrollPosition.Middle,false);
                TableView.LayoutIfNeeded();
                if(UIAccessibility.IsVoiceOverRunning && TableView.CellAt(path) is { } cell)
                    UIAccessibility.PostNotification(UIAccessibilityPostNotification.LayoutChanged,cell);
            }
            returnTarget=null;
            return;
        }
        if (returnTarget is { } previous && UIAccessibility.IsVoiceOverRunning && HasRows) {
            (int s,int r)? match=null;
            for(int s=0;s<sections.Count && match==null;s++)
                for(int r=0;r<sections[s].Items.Count;r++)
                    if(sections[s].Items[r].Name==previous.Name && sections[s].Items[r].Detail==previous.Detail) { match=(s,r); break; }
            for(int s=0;s<sections.Count && match==null;s++)
                for(int r=0;r<sections[s].Items.Count;r++)
                    if(sections[s].Items[r].Name==previous.Name) { match=(s,r); break; }
            if(match is {} found) UI.Focus(TableView,found.r,found.s);
            else if(previous.Section<sections.Count && sections[previous.Section].Items.Count>0)
                UI.Focus(TableView,Math.Min(previous.Row,sections[previous.Section].Items.Count-1),previous.Section);
            else FocusFirst();
        }
        returnTarget=null;
    }
    public override void ViewDidDisappear(bool animated)
    {
        base.ViewDidDisappear(animated);
        fontObserver?.Dispose();fontObserver=null;
        localeObserver?.Dispose();localeObserver=null;
        timeObserver?.Dispose();timeObserver=null;
        activeObserver?.Dispose();activeObserver=null;
        if (IsMovingFromParentViewController || NavigationController?.TopViewController != this || TabBarController?.SelectedViewController!=NavigationController) busy?.Cancel();
    }
    public void Refresh()
    {
        sections.Clear();
        try { build(this); } catch (Exception ex) { Add("无法载入",null,ex.Message); }
        if (sections.Count==0) Add("暂无内容");
        TableView.ReloadData();
    }
    public void RefreshRestoredBook(string id,string title)
    {
        Refresh();
        // Let Work finish removing its temporary navigation controls before restoring focus.
        BeginInvokeOnMainThread(()=>{
            if(ViewIfLoaded?.Window==null || NavigationController?.TopViewController!=this) return;
            if(UIAccessibility.IsVoiceOverRunning && sections.Count>0) {
                int row=sections[0].Items.FindIndex(item=>item.BookKey==id);
                if(row>=0) {
                    var path=NSIndexPath.FromRowSection(row,0);
                    TableView.LayoutIfNeeded();
                    if(TableView.CellAt(path) is {} cell)
                        UIAccessibility.PostNotification(UIAccessibilityPostNotification.LayoutChanged,cell);
                }
            }
            UI.Say($"已将《{title}》恢复到书架",queue:true);
        });
    }
    public void Back() => NavigationController?.PopViewController(UI.Animate);
    public override nint NumberOfSections(UITableView table) => sections.Count;
    public override nint RowsInSection(UITableView table,nint section) => sections[(int)section].Items.Count;
    // Supplying TitleForHeader too makes UIKit draw its own text over SectionHeaderView.
    public override nfloat GetHeightForHeader(UITableView table,nint section) =>
        string.IsNullOrEmpty(sections[(int)section].Title) ? 0.01f : UITableView.AutomaticDimension;
    public override nfloat EstimatedHeightForHeader(UITableView table,nint section) =>
        string.IsNullOrEmpty(sections[(int)section].Title) ? 0.01f : 44;
    public override UIView GetViewForHeader(UITableView table,nint section)
    {
        var title=sections[(int)section].Title;
        if(string.IsNullOrEmpty(title)) return null!;
        var header=table.DequeueReusableHeaderFooterView("header") as SectionHeaderView
            ?? new SectionHeaderView(new NSString("header"));
        header.Configure(title,$"menu.{Title}.header.{section}",(int)section);
        return header;
    }
    public override UITableViewCell GetCell(UITableView table,NSIndexPath path)
    {
        var list=sections[path.Section].Items;
        var item=list[path.Row];
        if(item.Menu is {} menuChoice) {
            var menuCell=table.DequeueReusableCell("menu") as MenuCell
                ?? new MenuCell(UITableViewCellStyle.Default,"menu");
            menuCell.Configure(item.Name,menuChoice.Options,menuChoice.Selected,idx=>{
                menuChoice.Choose(idx);
                Refresh();
            },$"menu.{Title}.{path.Section}.{path.Row}");
            return menuCell;
        }
        var cell=item.Adjust!=null
            ? (table.DequeueReusableCell("adjustable") as AdjustableCell ?? new AdjustableCell(UITableViewCellStyle.Default,"adjustable"))
            : (table.DequeueReusableCell("choice") ?? new UITableViewCell(UITableViewCellStyle.Default,"choice"));
        if(cell is AdjustableCell adjustable) adjustable.Adjust=forward=>{
            string? updated=item.Adjust?.Invoke(forward);
            if(updated!=null && path.Section<sections.Count && path.Row<sections[path.Section].Items.Count)
                sections[path.Section].Items[path.Row]=sections[path.Section].Items[path.Row] with {Detail=updated};
            return updated;
        };
        var content=UI.Text(item.Name,item.Detail);
        if(item.Destructive) content.TextProperties.Color=UIColor.SystemRed;
        if ((item.Cover is {Length:>0} || item.BookKey!=null) && !UI.Large && table.Bounds.Width>=360) {
            content.Image=BookArt.Cover(item.BookKey??item.Name,item.Name,item.Cover,44f,60f);
            content.ImageProperties.MaximumSize=new CoreGraphics.CGSize(44,60);
            content.ImageProperties.CornerRadius=6;
        } else if (item.Symbol is {Length:>0} sym && !UI.Large && table.Bounds.Width>=360) {
            content.Image=UIImage.GetSystemImage(sym);
            content.ImageProperties.TintColor=UIColor.SystemBlue;
            content.ImageProperties.MaximumSize=new CoreGraphics.CGSize(24,24);
        }
        cell.ContentConfiguration=content;
        cell.BackgroundConfiguration=null;
        if(item.Loading) {
            var spinner=new UIActivityIndicatorView(UIActivityIndicatorViewStyle.Medium) {IsAccessibilityElement=false};
            spinner.StartAnimating();
            cell.AccessoryView=spinner;
            cell.Accessory=UITableViewCellAccessory.None;
        } else {
            cell.AccessoryView=null;
            cell.Accessory=item.Selected ? UITableViewCellAccessory.Checkmark
                : (!item.Destructive && item.Run!=null && item.Adjust==null ? UITableViewCellAccessory.DisclosureIndicator : UITableViewCellAccessory.None);
        }
        cell.SelectionStyle=item.Run == null ? UITableViewCellSelectionStyle.None : UITableViewCellSelectionStyle.Default;
        cell.IsAccessibilityElement=true;
        cell.AccessibilityIdentifier=$"menu.{Title}.{path.Section}.{path.Row}";
        cell.AccessibilityLabel=item.Name;
        cell.AccessibilityValue=item.Detail;
        cell.AccessibilityHint=item.Hint;
        var traits=item.Run == null ? UIAccessibilityTrait.StaticText : UIAccessibilityTrait.Button;
        if(item.Selected) traits|=UIAccessibilityTrait.Selected;
        if(item.Adjust!=null) traits|=UIAccessibilityTrait.Adjustable;
        cell.AccessibilityTraits=traits;
        cell.AccessibilityCustomActions=item.Options?.Select(action=>new UIAccessibilityCustomAction(action.Label,
            (UIAccessibilityCustomActionHandler)(_=>{Execute(action);return true;}))).ToArray();
        return cell;
    }
    bool selectingResult;
    Option? afterSearch;
    void Execute(Option option)
    {
        if(NavigationController?.TopViewController!=this || PresentedViewController!=null || View?.Window==null) return;
        if(busy!=null) {
            if(selectingResult && afterSearch==null) {
                afterSearch=option;
                busy.Cancel();
            } else UI.Say("已有任务正在处理");
            return;
        }
        try {option.Run();} catch(Exception ex) {this.Notice("操作未完成",ex.Message);}
    }
    public override UIContextMenuConfiguration? GetContextMenuConfiguration(UITableView table,NSIndexPath path,CoreGraphics.CGPoint point)
    {
        if(path.Section>=sections.Count || path.Row>=sections[path.Section].Items.Count ||
            sections[path.Section].Items[path.Row].Options is not {} actions) return null;
        return UIContextMenuConfiguration.Create(null,null,_=>UIMenu.Create(actions.Select(option=>{
            var action=UIAction.Create(option.Label,null,null,_=>BeginInvokeOnMainThread(()=>Execute(option)));
            if(option.Destructive) action.Attributes=UIMenuElementAttributes.Destructive;
            return action;
        }).ToArray()));
    }
    public override void RowSelected(UITableView table,NSIndexPath path)
    {
        table.DeselectRow(path,false);
        if (path.Section>=sections.Count || path.Row>=sections[path.Section].Items.Count) return;
        var item=sections[path.Section].Items[path.Row];
        if (item.Run==null) return;
        returnTarget=(item.Name,item.Detail,path.Section,path.Row);
        try { item.Run?.Invoke(); } catch (Exception ex) { this.Notice("操作未完成",ex.Message); }
    }
    public async void Work(string status,Func<CancellationToken,Task> action,bool streamingSearch=false,int timeoutSeconds=90)
    {
        if (busy!=null) { UI.Say("已有任务正在处理"); return; }
        using var task = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        busy=task;
        selectingResult=streamingSearch;
        var old=NavigationItem.RightBarButtonItem;
        NavigationItem.RightBarButtonItem=new UIBarButtonItem("取消",UIBarButtonItemStyle.Plain,(_,_)=>task.Cancel());
        NavigationItem.Prompt=status;
        UI.Say(status);
        try { await action(task.Token); }
        catch (OperationCanceledException) { if(afterSearch==null && View?.Window!=null) UI.Say("操作已取消或超时"); }
        catch (Exception ex) { this.Notice("操作未完成",ex.Message); }
        finally {
            busy=null; selectingResult=false;
            NavigationItem.RightBarButtonItem=old; NavigationItem.Prompt=null;
            var next=afterSearch;
            afterSearch=null;
            if(next!=null) BeginInvokeOnMainThread(()=>Execute(next));
        }
    }
    static UTType[] BookTypes()
    {
        var list=new List<UTType> {UTTypes.PlainText,UTTypes.Epub,UTTypes.Html,UTTypes.Rtf,UTTypes.Pdf};
        foreach(var ext in new[]{"mobi","azw","azw3","prc","fb2","docx","md","markdown","xhtml"})
            if(UTType.CreateFromExtension(ext) is {} t && !list.Contains(t)) list.Add(t);
        return list.ToArray();
    }
    public void Pick(bool books,Func<string,CancellationToken,Task> selected,bool backup=false,bool sources=false)
    {
        UTType[] types=sources?[UTTypes.Json,UTTypes.PlainText,UTTypes.Zip]:backup?[UTTypes.Zip]:books?BookTypes():[UTTypes.Json,UTTypes.PlainText];
        var picker=new UIDocumentPickerViewController(types,true);
        picker.DidPickDocumentAtUrls+=(_,args)=> {
            if (args.Urls.FirstOrDefault()?.Path is not string path) return;
            void Process()=>Work("正在读取文件",ct=>selected(path,ct));
            if (picker.PresentingViewController!=null) picker.DismissViewController(false,Process);
            else BeginInvokeOnMainThread(Process);
        };
        PresentViewController(picker,UI.Animate,null);
    }
}