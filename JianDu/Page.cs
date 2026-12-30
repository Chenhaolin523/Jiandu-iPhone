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
    // Black on white and white on black, like Apple Books. Covers bring the colour, and every control keeps full contrast.
    public static readonly UIColor Accent=UIColor.Label;
    // New chapters. At least 6:1 on every background they appear on.
    public static readonly UIColor Fresh=UIColor.FromDynamicProvider(traits=>
        traits.UserInterfaceStyle==UIUserInterfaceStyle.Dark ? UIColor.FromRGB(255,159,92) : UIColor.FromRGB(168,66,0));
    // SystemRed is only 3.6:1 on white, too little for text of this size.
    public static readonly UIColor Danger=UIColor.FromDynamicProvider(traits=>
        traits.UserInterfaceStyle==UIUserInterfaceStyle.Dark ? UIColor.FromRGB(255,118,110) : UIColor.FromRGB(192,28,22));
    // Book pages sit on a plain background. Settings keep the grouped look of the system.
    public static void MakePlain(UITableView table)
    {
        table.Tag=1;
        table.BackgroundColor=UIColor.SystemBackground;
    }
    public static bool IsPlain(UITableView table)=>table.Tag==1;
    public static UIFont Bold(UIFont? font)
    {
        font??=BodyFont;
        return font.FontDescriptor.CreateWithTraits(UIFontDescriptorSymbolicTraits.Bold) is {} bold
            ? UIFont.FromDescriptor(bold,0) ?? font : font;
    }
    public static UILabel Label(UIFont? font,UIColor? color=null,int lines=0,UITextAlignment align=UITextAlignment.Natural)=>new() {
        Font=font??BodyFont,TextColor=color??UIColor.Label,Lines=lines,TextAlignment=align,
        AdjustsFontForContentSizeCategory=true,IsAccessibilityElement=false,TranslatesAutoresizingMaskIntoConstraints=false
    };
    public static UIButton Pill(string title,string? symbol,bool primary,Action run)
    {
        var button=new UIButton(UIButtonType.System) {TranslatesAutoresizingMaskIntoConstraints=false};
        SetPill(button,title,symbol,primary);
        button.TouchUpInside+=(_,_)=>run();
        var minimum=button.HeightAnchor.ConstraintGreaterThanOrEqualTo(50);
        minimum.Priority=999; // Hidden stack buttons need a zero height.
        minimum.Active=true;
        return button;
    }
    public static void SetPill(UIButton button,string title,string? symbol,bool primary)
    {
        var look=primary?UIButtonConfiguration.FilledButtonConfiguration:UIButtonConfiguration.GrayButtonConfiguration;
        look.Title=title;
        look.CornerStyle=UIButtonConfigurationCornerStyle.Capsule;
        look.ContentInsets=new NSDirectionalEdgeInsets(12,20,12,20);
        look.ImagePadding=8;
        // Keep the full command visible on small screens at accessibility text sizes.
        look.TitleLineBreakMode=UILineBreakMode.WordWrap;
        if(symbol!=null && !Large) look.Image=UIImage.GetSystemImage(symbol);
        if(primary) look.BaseBackgroundColor=Accent;
        look.BaseForegroundColor=primary?UIColor.SystemBackground:UIColor.Label;
        button.Configuration=look;
        button.IsAccessibilityElement=true;
        button.AccessibilityTraits|=UIAccessibilityTrait.Button;
        button.AccessibilityLabel=title;
    }
    // The controller that can present something right now.
    public static UIViewController? Top()
    {
        var top=Window?.RootViewController;
        while(top?.PresentedViewController is {IsBeingDismissed:false} next) top=next;
        return top;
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
    public static UIWindow? Window;
    // For results that change nothing else on the page. Everyone gets the same words, spoken and on screen.
    public static void Report(string text,bool queue=false)
    {
        Say(text,queue);
        if(Window!=null) Toast.Show(Window,text);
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
        } else Report(string.IsNullOrEmpty(text)?title:$"{title}，{text}");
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
    // SecondaryLabel is about 3.4:1 on white. Small text needs 4.5:1.
    public static readonly UIColor DetailColor=UIColor.FromDynamicProvider(traits=>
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
        content.SecondaryTextProperties.Color=DetailColor;
        int inset=Large?10:16;
        content.DirectionalLayoutMargins=new NSDirectionalEdgeInsets(14,inset,14,inset);
        return content;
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
        label.Font=UI.Bold(UIFont.PreferredTitle3);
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
        titleLabel.Font=UI.Bold(UIFont.PreferredTitle3);

        clearButton.SetTitle("清空",UIControlState.Normal);
        clearButton.TitleLabel!.Font=UIFont.PreferredSubheadline ?? UI.BodyFont;
        clearButton.TitleLabel.AdjustsFontForContentSizeCategory=true;
        clearButton.IsAccessibilityElement=true;
        clearButton.AccessibilityLabel="清空搜索历史";
        clearButton.SetInputLabels("清空","清空搜索历史");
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
        Font=UIFont.PreferredSubheadline ?? UI.BodyFont,TextColor=UI.DetailColor,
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
    readonly UIImageView icon=new() {IsAccessibilityElement=false,ContentMode=UIViewContentMode.Center};
    public MenuCell(UITableViewCellStyle style,string reuse) : base(style,reuse)
    {
        SelectionStyle=UITableViewCellSelectionStyle.None;
        IsAccessibilityElement=false;
        chevron.SizeToFit();
        var words=Look.Stack(UILayoutConstraintAxis.Vertical,5,UIStackViewAlignment.Fill,nameLabel,choiceLabel);
        var labels=Look.Stack(UILayoutConstraintAxis.Horizontal,16,UIStackViewAlignment.Center,icon,words);
        labels.UserInteractionEnabled=false;
        icon.SetContentHuggingPriority(1000,UILayoutConstraintAxis.Horizontal);
        icon.SetContentCompressionResistancePriority(1000,UILayoutConstraintAxis.Horizontal);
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
    public void Configure(string title,string[] options,int selected,Action<int> choose,string identifier,string? symbol,UIColor? tile)
    {
        icon.Hidden=UI.Large || symbol==null || tile==null;
        if(!icon.Hidden) icon.Image=BookArt.Tile(symbol!,tile!);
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
        trigger.AccessibilityHint="显示可选项";
        trigger.AccessibilityIdentifier=identifier;
        ContentView.BringSubviewToFront(trigger);
    }
}

class Page : UITableViewController
{
    public record Option(string Label,Action Run,bool Destructive=false,string? Symbol=null);
    public record MenuChoice(string[] Options,int Selected,Action<int> Choose);
    sealed class Section(string? title)
    {
        public string? Title {get;}=title;
        public List<ListRow> Items {get;}=[];
    }
    readonly List<Section> sections=[];
    readonly Action<Page> build;
    CancellationTokenSource? busy;
    bool keepsRunning;
    NSObject? fontObserver,localeObserver,timeObserver,activeObserver;
    readonly bool showsLocalTime,plain;
    double builtWidth;
    bool hasGrid;
    // Rebuilt when a download ends, because the page shows how much of a book is saved.
    public bool ShowsDownloads {get;init;}
    (string Name,string? Detail,int Section,int Row,bool Card)? returnTarget;
    (int Section,int Row)? initialTarget;
    public (string Summary,string Detail)? ImportResult {get;set;}
    public bool HasRows => sections.Any(s=>s.Items.Count>0);
    public Page(string title,Action<Page> contents,bool showsLocalTime=false,bool plain=false) : base(UITableViewStyle.InsetGrouped)
    {
        this.showsLocalTime=showsLocalTime;
        this.plain=plain;
        Title=title;
        build=contents;
        // Let UIKit use each screen's own Title for the child page's back button (e.g. "书架，返回按钮", "设置，返回按钮").
    }
    public Page FocusRowOnOpen(int row,int section=0)
    {
        initialTarget=(section,row);
        return this;
    }
    public void Add(ListRow row)
    {
        if(sections.Count==0) sections.Add(new Section(null));
        sections[^1].Items.Add(row);
    }
    public void Add(string name,Action? run=null,string? detail=null,bool selected=false,Option[]? options=null,string? symbol=null,
        Func<bool,string?>? adjust=null,string? hint=null,bool loading=false,string? bookKey=null,bool destructive=false)=>
        Add(new ListRow(name,detail,run) {
            Selected=selected,Options=options,Symbol=symbol,Adjust=adjust,Hint=hint,Loading=loading,Destructive=destructive,
            CoverKey=bookKey,CoverData=bookKey==null?null:()=>State.Db.Cover(bookKey)
        });
    public void Menu(string name,string[] options,int selected,Action<int> choose,string? symbol=null,UIColor? tile=null)=>
        Add(new ListRow(name,options[Math.Clamp(selected,0,options.Length-1)]) {Menu=new(options,selected,choose),Symbol=symbol,Tile=tile});
    public void Header(string name) => sections.Add(new Section(name));
    public void Empty(string symbol,string title,string text)=>
        Add(new ListRow(title,text) {Look=RowLook.Empty,Symbol=symbol});
    // Covers side by side. Rotation and iPad widths change how many fit.
    // Larger text gets fewer and wider covers.
    int Columns=>UI.BodyFont.PointSize>=21?Math.Max(2,(int)(TableWidth/180)):Math.Max(3,(int)(TableWidth/128));
    double TableWidth=>TableView.Bounds.Width>0?TableView.Bounds.Width:390;
    public void Grid(IEnumerable<ListRow> books)
    {
        hasGrid=true;
        builtWidth=TableWidth;
        foreach(var line in books.Chunk(Columns)) Add(new ListRow("") {Books=line});
    }
    public override void ViewDidLayoutSubviews()
    {
        base.ViewDidLayoutSubviews();
        double width=TableView.Bounds.Width;
        if(!hasGrid || width<=0 || Math.Abs(width-builtWidth)<1) return;
        builtWidth=width;
        BeginInvokeOnMainThread(()=>{ if(IsViewLoaded && hasGrid) RefreshInPlace(); });
    }
    public void FocusFirst()
    {
        for(int s=0;s<sections.Count;s++) {
            if(sections[s].Items.Count>0) { UI.Focus(TableView,0,s); return; }
        }
    }
    public override void ViewWillAppear(bool animated)
    {
        base.ViewWillAppear(animated);
        NavigationController?.SetToolbarHidden(true,false);
        if(plain) UI.MakePlain(TableView);
        UI.Layout(TableView);
        fontObserver?.Dispose();
        fontObserver=UIApplication.Notifications.ObserveContentSizeCategoryChanged((_,_)=>{
            var first=TableView.IndexPathsForVisibleRows?.FirstOrDefault();
            UI.Layout(TableView);
            // Large text replaces the cover grid with a list, so the rows themselves change.
            Refresh();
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
            if(Find(previous.Name,previous.Detail,previous.Card) is {} found) FocusRow(found.Row,found.Section,previous.Name);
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
        // An import or export is not tied to the page that started it.
        if (keepsRunning) return;
        if (IsMovingFromParentViewController || NavigationController?.TopViewController != this || TabBarController?.SelectedViewController!=NavigationController) busy?.Cancel();
    }
    // The book to continue with is on the shelf twice, on its card and among the others. Prefer the kind that was used.
    (int Section,int Row)? Find(string name,string? detail,bool card)
    {
        var rows=sections.SelectMany((section,s)=>section.Items.Select((row,r)=>(Row:row,At:(Section:s,Row:r)))).Where(x=>x.Row.Holds(name))
            .OrderByDescending(x=>(x.Row.Look==RowLook.Continue)==card)
            .ThenByDescending(x=>detail!=null && (x.Row.Detail==detail || x.Row.Books?.Any(b=>b.FocusKey==name && b.Detail==detail)==true));
        foreach(var (_,at) in rows) return at;
        return null;
    }
    void FocusRow(int row,int section,string name)
    {
        if(sections[section].Items[row].Books==null) { UI.Focus(TableView,row,section); return; }
        var path=NSIndexPath.FromRowSection(row,section);
        TableView.ScrollToRow(path,UITableViewScrollPosition.Middle,false);
        TableView.LayoutIfNeeded();
        if(UIAccessibility.IsVoiceOverRunning && (TableView.CellAt(path) as CoverGridCell)?.Tile(name) is {} tile)
            UIAccessibility.PostNotification(UIAccessibilityPostNotification.LayoutChanged,tile);
    }
    // Rebuilds the rows after background work and leaves VoiceOver on the row it was reading.
    public void RefreshInPlace()
    {
        if(!IsViewLoaded) return;
        string? name=null;
        bool card=false;
        if(UIAccessibility.IsVoiceOverRunning && ViewIfLoaded?.Window!=null) foreach(var cell in TableView.VisibleCells) {
            if(cell is CoverGridCell grid) name??=grid.FocusedName;
            else if(cell.AccessibilityElementIsFocused()) {
                name??=(cell as ListCell)?.FocusKey??(cell as ContinueCell)?.FocusKey??cell.AccessibilityLabel;
                card=cell is ContinueCell;
            }
        }
        Refresh();
        if(name==null || ViewIfLoaded?.Window==null || UI.Top()!=TabBarController || Find(name,null,card) is not {} found) return;
        TableView.LayoutIfNeeded();
        var now=TableView.CellAt(NSIndexPath.FromRowSection(found.Row,found.Section));
        UIView? target=now is CoverGridCell line?line.Tile(name):now;
        if(target!=null) UIAccessibility.PostNotification(UIAccessibilityPostNotification.LayoutChanged,target);
    }
    // Shows a row with the same name anew and lets its height change, while every other row stays where it is.
    public void Replace(ListRow row)
    {
        for(int s=0;s<sections.Count;s++) {
            int r=sections[s].Items.FindIndex(x=>x.Name==row.Name);
            if(r<0) continue;
            sections[s].Items[r]=row;
            if(!IsViewLoaded || TableView.CellAt(NSIndexPath.FromRowSection(r,s)) is not ListCell cell) return;
            cell.Show(row,TableView,cell.AccessibilityIdentifier,Execute);
            UIView.PerformWithoutAnimation(()=>{TableView.BeginUpdates();TableView.EndUpdates();});
            return;
        }
    }
    // Progress on one row, without disturbing anything around it.
    public void UpdateDetail(string name,string detail)
    {
        for(int s=0;s<sections.Count;s++)
            for(int r=0;r<sections[s].Items.Count;r++) {
                if(sections[s].Items[r].Name!=name) continue;
                sections[s].Items[r]=sections[s].Items[r] with {Detail=detail};
                if(IsViewLoaded) (TableView.CellAt(NSIndexPath.FromRowSection(r,s)) as ListCell)?.SetDetail(detail);
                return;
            }
    }
    public void Refresh()
    {
        sections.Clear();
        hasGrid=false;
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
                int row=sections[0].Items.FindIndex(item=>item.CoverKey==id);
                if(row>=0) {
                    var path=NSIndexPath.FromRowSection(row,0);
                    TableView.LayoutIfNeeded();
                    if(TableView.CellAt(path) is {} cell)
                        UIAccessibility.PostNotification(UIAccessibilityPostNotification.LayoutChanged,cell);
                }
            }
            UI.Report($"已将《{title}》恢复到书架",queue:true);
        });
    }
    // Pulling the page down, or a three-finger swipe down at its top with VoiceOver.
    public void OnPull(Action refresh)
    {
        var control=new UIRefreshControl();
        control.ValueChanged+=async (_,_)=>{
            // Rows must not change under a finger that is still pulling, nor while the page settles.
            do await Task.Delay(350); while(TableView.Dragging);
            control.EndRefreshing();
            await Task.Delay(300);
            refresh();
        };
        RefreshControl=control;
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
        string identifier=$"menu.{Title}.{path.Section}.{path.Row}";
        if(item.Menu is {} menuChoice) {
            var menuCell=table.DequeueReusableCell("menu") as MenuCell
                ?? new MenuCell(UITableViewCellStyle.Default,"menu");
            menuCell.Configure(item.Name,menuChoice.Options,menuChoice.Selected,idx=>{
                menuChoice.Choose(idx);
                Refresh();
            },identifier,item.Symbol,item.Tile);
            return menuCell;
        }
        if(item.Books is {} books) {
            string reuse="grid"+Columns;
            var grid=table.DequeueReusableCell(reuse) as CoverGridCell ?? new CoverGridCell(Columns,reuse);
            grid.Show(books,TableWidth,identifier,book=>{
                returnTarget=(book.FocusKey,book.Detail,path.Section,path.Row,false);
                try { book.Run?.Invoke(); } catch(Exception ex) { this.Notice("操作未完成",ex.Message); }
            },Execute);
            return grid;
        }
        if(item.Top is {} top) {
            var head=new BookTopCell("top");
            head.Show(top,identifier);
            return head;
        }
        if(item.Look==RowLook.Continue) {
            var card=table.DequeueReusableCell("continue") as ContinueCell ?? new ContinueCell("continue");
            card.Show(item,table,identifier);
            return card;
        }
        if(item.Look==RowLook.Empty) {
            var empty=table.DequeueReusableCell("empty") as EmptyCell ?? new EmptyCell("empty");
            empty.Show(item,identifier);
            return empty;
        }
        var cell=ListCell.For(table);
        cell.Show(item,table,identifier,Execute,updated=>{
            if(RowAt(path) is {} current && current.Name==item.Name) sections[path.Section].Items[path.Row]=current with {Detail=updated};
        });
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
            } else UI.Report("已有任务正在处理");
            return;
        }
        try {option.Run();} catch(Exception ex) {this.Notice("操作未完成",ex.Message);}
    }
    ListRow? RowAt(NSIndexPath path)=>path.Section<sections.Count && path.Row<sections[path.Section].Items.Count
        ?sections[path.Section].Items[path.Row]:null;
    public override UIContextMenuConfiguration? GetContextMenuConfiguration(UITableView table,NSIndexPath path,CoreGraphics.CGPoint point)=>
        RowAt(path) is {} row?Rows.ContextMenu(row,Execute):null;
    public override UISwipeActionsConfiguration? GetTrailingSwipeActionsConfiguration(UITableView table,NSIndexPath path)=>
        RowAt(path) is {} row?Rows.Swipe(row,Execute):null;
    public override void RowSelected(UITableView table,NSIndexPath path)
    {
        table.DeselectRow(path,false);
        if (RowAt(path) is not {Run:{} run} item) return;
        returnTarget=(item.FocusKey,item.Detail,path.Section,path.Row,item.Look==RowLook.Continue);
        try { run(); } catch (Exception ex) { this.Notice("操作未完成",ex.Message); }
    }
    public async void Work(string status,Func<CancellationToken,Task> action,bool streamingSearch=false,int timeoutSeconds=90,bool keepRunning=false)
    {
        if (busy!=null) { UI.Report("已有任务正在处理"); return; }
        using var task = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        bool stopped=false;
        busy=task;
        keepsRunning=keepRunning;
        selectingResult=streamingSearch;
        using var notice=new BusyNotice(this,status,()=>{stopped=true;task.Cancel();});
        try { await action(task.Token); }
        catch (OperationCanceledException) {
            // Leaving the page cancels quietly. A tap on Cancel and a timeout both get an answer.
            if(stopped) UI.Report("已取消");
            else if(afterSearch==null && (keepRunning || View?.Window!=null)) UI.Report("操作超时，请重试");
        }
        catch (Exception ex) { this.Notice("操作未完成",ex.Message); }
        finally {
            busy=null; selectingResult=false; keepsRunning=false;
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
    // The picker hands over copies, so several books can be imported one after another.
    public void PickBooks(Action<NSUrl[]> selected)
    {
        var picker=new UIDocumentPickerViewController(BookTypes(),true) {AllowsMultipleSelection=true};
        Present(picker,urls=>selected(urls));
    }
    public void Pick(Func<string,CancellationToken,Task> selected,bool backup=false,bool sources=false)
    {
        UTType[] types=sources?[UTTypes.Json,UTTypes.PlainText,UTTypes.Zip]:backup?[UTTypes.Zip]:[UTTypes.Json,UTTypes.PlainText];
        Present(new UIDocumentPickerViewController(types,true),urls=>{
            if(urls[0].Path is string path) Work("正在读取文件",ct=>selected(path,ct),keepRunning:true);
        });
    }
    void Present(UIDocumentPickerViewController picker,Action<NSUrl[]> selected)
    {
        picker.DidPickDocumentAtUrls+=(_,args)=> {
            var urls=args.Urls;
            if (urls.Length==0) return;
            if (picker.PresentingViewController!=null) picker.DismissViewController(false,()=>selected(urls));
            else BeginInvokeOnMainThread(()=>selected(urls));
        };
        PresentViewController(picker,UI.Animate,null);
    }
}
