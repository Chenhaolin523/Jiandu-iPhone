using Accessibility;
using CoreGraphics;
using Foundation;
using UIKit;

// One description of a list row. Every table builds its cells, menus and VoiceOver output from it.
enum RowLook { List, Continue, Empty }
sealed record ListRow(string Name,string? Detail=null,Action? Run=null)
{
    public RowLook Look {get;init;}
    // One line of the cover grid. The row itself is only a container.
    public ListRow[]? Books {get;init;}
    public BookTop? Top {get;init;}
    // VoiceOver name, when it should say more than the visible title.
    public string? Label {get;init;}
    public string? Author {get;init;}
    // News about the row, in front of the detail and in its own colour.
    public string? Badge {get;init;}
    // Under a cover there is room for one short status.
    public string? Short {get;init;}
    // Read so far, from 0 to 1.
    public float? Share {get;init;}
    // Colour behind the symbol, as in the system settings.
    public UIColor? Tile {get;init;}
    // Paper colour of a text sample. The sample brings its own font as well.
    public UIColor? Paper {get;init;}
    // A small state symbol at the end of the row. Say it in Extra as well.
    public string? Mark {get;init;}
    // A title is not unique: two editions or sources can have different progress.
    public string FocusKey=>CoverKey??Name;
    public bool Holds(string key)=>Books==null?FocusKey==key:Books.Any(x=>x.FocusKey==key);
    public Page.Option[]? Options {get;init;}
    public Page.MenuChoice? Menu {get;init;}
    public string? Symbol {get;init;}
    public bool QuietSymbol {get;init;}
    // Decorative symbols give way to large text. One that shows a state must stay.
    public bool KeepSymbol {get;init;}
    // A cover is loaded only when the row becomes visible.
    public string? CoverKey {get;init;}
    public Func<byte[]?>? CoverData {get;init;}
    public bool Selected {get;init;}
    public bool Loading {get;init;}
    public bool Destructive {get;init;}
    public bool Disclosure {get;init;}=true;
    public Func<bool,string?>? Adjust {get;init;}
    public string? Hint {get;init;}
    // Short VoiceOver value. The rest of the visible detail stays available in the More Content rotor.
    public string? Spoken {get;init;}
    public (string Label,string Value)[]? Extra {get;init;}
    public NSAttributedString? Rich {get;init;}
}

[ObjCRuntime.Adopts("AXCustomContentProvider")]
sealed class ListCell(UITableViewCellStyle style,string reuse) : UITableViewCell(style,reuse)
{
    ListRow row=new("");
    Action<string>? adjusted;

    [Export("accessibilityCustomContent")]
    public AXCustomContent[] MoreContent {get;set;}=[];

    public static ListCell For(UITableView table)=>
        table.DequeueReusableCell("row") as ListCell ?? new ListCell(UITableViewCellStyle.Default,"row");

    public void Show(ListRow value,UITableView table,string? identifier,Action<Page.Option>? run=null,Action<string>? onAdjusted=null)
    {
        row=value;
        adjusted=onAdjusted;
        bool roomy=!UI.Large && table.Bounds.Width>=360;
        var content=UI.Text(row.Name,row.Detail);
        if(row.CoverKey!=null) content.TextProperties.Font=UIFont.PreferredHeadline ?? UI.BodyFont;
        if(row.Rich!=null) content.AttributedText=row.Rich;
        if(row.Badge is {Length:>0} badge) content.SecondaryAttributedText=Look.Status(badge,row.Detail,UIFont.PreferredSubheadline);
        if(row.Destructive) content.TextProperties.Color=UI.Danger;
        // The chosen row stands out by weight as well as by its checkmark.
        if(row.Selected && row.CoverKey==null && row.Rich==null) content.TextProperties.Font=UI.Bold(UIFont.PreferredBody);
        if(roomy && row.CoverKey is {} key) {
            content.Image=BookArt.Cover(key,row.Name,row.CoverData,52,75);
            content.ImageProperties.MaximumSize=new CGSize(52,75);
            content.ImageToTextPadding=14;
        } else if((roomy || row.KeepSymbol) && row.Symbol is {Length:>0} symbol) {
            if(row.Tile is {} colour) content.Image=BookArt.Tile(symbol,colour);
            else {
                content.Image=UIImage.GetSystemImage(symbol);
                content.ImageProperties.TintColor=row.QuietSymbol?UI.DetailColor:UI.Accent;
                content.ImageProperties.MaximumSize=new CGSize(24,24);
            }
        }
        ContentConfiguration=content;
#pragma warning disable CA1422
        BackgroundConfiguration=UI.IsPlain(table)?UIBackgroundConfiguration.ListPlainCellConfiguration:null;
        if(row.Paper is {} paper) {
            content.TextProperties.AdjustsFontForContentSizeCategory=false;
            content.DirectionalLayoutMargins=new NSDirectionalEdgeInsets(20,20,20,20);
            ContentConfiguration=content;
            var sheet=UIBackgroundConfiguration.ListGroupedCellConfiguration;
            sheet.BackgroundColor=paper;
            BackgroundConfiguration=sheet;
        }
#pragma warning restore CA1422
        AccessoryView=null;
        Accessory=UITableViewCellAccessory.None;
        if(row.Loading) {
            var spinner=new UIActivityIndicatorView(UIActivityIndicatorViewStyle.Medium) {IsAccessibilityElement=false};
            spinner.StartAnimating();
            AccessoryView=spinner;
        } else if(row.Options is {Length:>0} options && run!=null) AccessoryView=MoreButton(options,run);
        else if(row.Selected) Accessory=UITableViewCellAccessory.Checkmark;
        else if(row.Mark is {} mark) {
            var state=new UIImageView(UIImage.GetSystemImage(mark)) {TintColor=UI.DetailColor,IsAccessibilityElement=false};
            state.SizeToFit();
            AccessoryView=state;
        }
        else if(row.Disclosure && !row.Destructive && row.Run!=null && row.Adjust==null)
            Accessory=UITableViewCellAccessory.DisclosureIndicator;
        SelectionStyle=row.Run==null?UITableViewCellSelectionStyle.None:UITableViewCellSelectionStyle.Default;

        IsAccessibilityElement=true;
        AccessibilityIdentifier=identifier;
        AccessibilityLabel=row.Label??row.Name;
        // Voice Control users say what they can see.
        this.SetInputLabels(row.Name);
        AccessibilityValue=row.Spoken??row.Detail;
        AccessibilityHint=row.Hint;
        var traits=row.Run==null?UIAccessibilityTrait.StaticText:UIAccessibilityTrait.Button;
        if(row.Selected) traits|=UIAccessibilityTrait.Selected;
        if(row.Adjust!=null) traits|=UIAccessibilityTrait.Adjustable;
        if(row.Loading) traits|=UIAccessibilityTrait.UpdatesFrequently;
        AccessibilityTraits=traits;
        AccessibilityCustomActions=run==null?null:row.Options?.Select(option=>new UIAccessibilityCustomAction(option.Label,
            (UIAccessibilityCustomActionHandler)(_=>{run(option);return true;}))).ToArray();
        MoreContent=row.Extra?.Select(x=>AXCustomContent.Create(x.Label,x.Value)).ToArray()??[];
    }
    // The same commands as the long-press menu, in plain sight. Assistive technologies use the row's custom actions.
    static UIButton MoreButton(Page.Option[] options,Action<Page.Option> run)
    {
        var button=new UIButton(UIButtonType.System) {
            Frame=new CGRect(0,0,44,44),
            TintColor=UI.DetailColor,
            Menu=Rows.Menu(options,run),
            ShowsMenuAsPrimaryAction=true,
            IsAccessibilityElement=false
        };
        button.SetImage(UIImage.GetSystemImage("ellipsis"),UIControlState.Normal);
        return button;
    }
    void Apply(bool forward)
    {
        if(row.Adjust?.Invoke(forward) is not string value) return;
        SetDetail(value);
        adjusted?.Invoke(value);
    }
    public string FocusKey=>row.FocusKey;
    public void SetDetail(string value)
    {
        if(ContentConfiguration is UIListContentConfiguration content) {
            content.SecondaryText=value;
            ContentConfiguration=content;
        }
        AccessibilityValue=value;
    }
    public override void AccessibilityIncrement()=>Apply(true);
    public override void AccessibilityDecrement()=>Apply(false);
}

static class Rows
{
    public static UIMenu Menu(Page.Option[] options,Action<Page.Option> run)=>UIMenu.Create(options.Select(option=>{
        var action=UIAction.Create(option.Label,option.Symbol is {} symbol?UIImage.GetSystemImage(symbol):null,null,
            _=>NSRunLoop.Main.BeginInvokeOnMainThread(()=>run(option)));
        if(option.Destructive) action.Attributes=UIMenuElementAttributes.Destructive;
        return action;
    }).ToArray());
    public static UIContextMenuConfiguration? ContextMenu(ListRow row,Action<Page.Option> run)=>
        row.Options is {Length:>0} options ? UIContextMenuConfiguration.Create(null,null,_=>Menu(options,run)) : null;
    // UIKit also offers swipe actions as VoiceOver custom actions. The row already provides those.
    public static UISwipeActionsConfiguration? Swipe(ListRow row,Action<Page.Option> run)
    {
        if(UIAccessibility.IsVoiceOverRunning || UIAccessibility.IsSwitchControlRunning) return null;
        var actions=(row.Options??[]).Where(option=>option.Destructive).Select(option=>{
            var action=UIContextualAction.FromContextualActionStyle(UIContextualActionStyle.Destructive,option.Label,
                (_,_,done)=>{done(false);NSRunLoop.Main.BeginInvokeOnMainThread(()=>run(option));});
            if(option.Symbol is {} symbol) action.Image=UIImage.GetSystemImage(symbol);
            return action;
        }).ToArray();
        if(actions.Length==0) return null;
        var swipe=UISwipeActionsConfiguration.FromActions(actions);
        // Every one of these asks for confirmation or cannot be undone, so a long swipe must not run it.
        swipe.PerformsFirstActionWithFullSwipe=false;
        return swipe;
    }
}

// Local work usually finishes at once. Status text, a Cancel button and speech appear only when it does not.
sealed class BusyNotice : IDisposable
{
    readonly UIViewController owner;
    readonly string status;
    readonly Action? cancel;
    NSTimer? timer;
    UIBarButtonItem[]? hidden;
    bool shown;
    public BusyNotice(UIViewController owner,string status,Action? cancel=null)
    {
        this.owner=owner;
        this.status=status;
        this.cancel=cancel;
        timer=NSTimer.CreateScheduledTimer(TimeSpan.FromMilliseconds(300),_=>Show());
    }
    void Show()
    {
        timer=null;
        shown=true;
        var item=owner.NavigationItem;
        item.Prompt=status;
        if(cancel!=null) {
            hidden=item.RightBarButtonItems;
            item.RightBarButtonItem=new UIBarButtonItem("取消",UIBarButtonItemStyle.Plain,(_,_)=>cancel());
        }
        UI.Say(status);
    }
    public void Dispose()
    {
        timer?.Invalidate();timer?.Dispose();timer=null;
        if(!shown) return;
        shown=false;
        owner.NavigationItem.Prompt=null;
        if(cancel!=null) owner.NavigationItem.RightBarButtonItems=hidden;
    }
}

// Speaks a count that can change faster than VoiceOver talks. Each count waits for the one before, and only the latest
// is spoken, so counts never pile up. They are queued and do not cut off a row that is being read.
sealed class SpokenProgress : IDisposable
{
    readonly Func<string?> latest;
    readonly NSObject finished;
    NSTimer? patience;
    string last="";
    bool talking,closed;
    public SpokenProgress(Func<string?> latest)
    {
        this.latest=latest;
        finished=UIView.Notifications.ObserveAnnouncementDidFinish((_,args)=>{
            // Other announcements (including the initial search prompt) must not release our queue.
            if(talking && args.Announcement==last) Next();
        });
    }
    void Next()
    {
        patience?.Invalidate();patience=null;
        talking=false;
        Changed();
    }
    public void Changed()
    {
        if(closed || talking || !UIAccessibility.IsVoiceOverRunning || latest() is not {Length:>0} text || text==last) return;
        last=text;
        talking=true;
        // VoiceOver does not always report the end, for example when the listener moved on.
        patience=NSTimer.CreateScheduledTimer(TimeSpan.FromSeconds(4),_=>Next());
        UI.Say(text,queue:true);
    }
    public void Dispose()
    {
        closed=true;
        patience?.Invalidate();patience=null;
        NSNotificationCenter.DefaultCenter.RemoveObserver(finished);
        finished.Dispose();
    }
}

// A short on-screen copy of a VoiceOver announcement, so nobody has to rely on sound or haptics alone.
sealed class Toast : UIVisualEffectView
{
    static Toast? current;
    NSTimer? timer;
    Toast(string text) : base(UIBlurEffect.FromStyle(UIBlurEffectStyle.SystemThickMaterial))
    {
        TranslatesAutoresizingMaskIntoConstraints=false;
        // VoiceOver already heard the announcement.
        AccessibilityElementsHidden=true;
        Layer.CornerRadius=18;
        Layer.MasksToBounds=true;
        Layer.BorderWidth=0.5f;
        Layer.BorderColor=UIColor.Separator.CGColor;
        var label=new UILabel {
            Text=text,
            Font=UIFont.PreferredSubheadline ?? UI.BodyFont,
            TextColor=UIColor.Label,
            TextAlignment=UITextAlignment.Center,
            Lines=0,
            AdjustsFontForContentSizeCategory=true,
            TranslatesAutoresizingMaskIntoConstraints=false
        };
        ContentView.AddSubview(label);
        NSLayoutConstraint.ActivateConstraints([
            label.LeadingAnchor.ConstraintEqualTo(ContentView.LeadingAnchor,18),
            label.TrailingAnchor.ConstraintEqualTo(ContentView.TrailingAnchor,-18),
            label.TopAnchor.ConstraintEqualTo(ContentView.TopAnchor,12),
            label.BottomAnchor.ConstraintEqualTo(ContentView.BottomAnchor,-12)
        ]);
        AddGestureRecognizer(new UITapGestureRecognizer(Remove));
    }
    public static void Show(UIWindow window,string text)
    {
        current?.Remove();
        var toast=new Toast(text);
        current=toast;
        window.AddSubview(toast);
        var safe=window.SafeAreaLayoutGuide;
        NSLayoutConstraint.ActivateConstraints([
            toast.TopAnchor.ConstraintEqualTo(safe.TopAnchor,8),
            toast.CenterXAnchor.ConstraintEqualTo(safe.CenterXAnchor),
            toast.LeadingAnchor.ConstraintGreaterThanOrEqualTo(safe.LeadingAnchor,16),
            toast.TrailingAnchor.ConstraintLessThanOrEqualTo(safe.TrailingAnchor,-16)
        ]);
        if(UI.Animate) {
            toast.Alpha=0;
            UIView.Animate(0.2,()=>{toast.Alpha=1;});
        }
        // Longer text stays longer. A tap dismisses it early.
        toast.timer=NSTimer.CreateScheduledTimer(TimeSpan.FromSeconds(Math.Clamp(3+text.Length*.12,4,10)),_=>toast.Remove());
    }
    void Remove()
    {
        timer?.Invalidate();timer=null;
        if(current==this) current=null;
        RemoveFromSuperview();
    }
}

static class A11y
{
    // Key-value coding reaches these iOS 13 properties without depending on how the binding exposes them.
    public static void SetInputLabels(this UIView view,params string[] labels)=>
        view.SetValueForKey(NSArray.FromStrings(labels),new NSString("accessibilityUserInputLabels"));
    // Voice Control, Switch Control and Full Keyboard Access then offer an element that VoiceOver still reads as plain text.
    public static void SetResponds(this UIView view,bool responds)=>
        view.SetValueForKey(NSNumber.FromBoolean(responds),new NSString("accessibilityRespondsToUserInteraction"));
}
