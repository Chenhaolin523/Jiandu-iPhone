using Accessibility;
using CoreGraphics;
using Foundation;
using UIKit;

// The larger building blocks of the book pages: cover grid, continue card, book header and empty pages.
sealed record BookTop(string Title,string Author,string Status,string Key,Func<byte[]?>? Cover)
{
    public float? Share {get;init;}
    public (string Title,string Symbol,bool Primary,Action Run)[] Buttons {get;init;}=[];
}

static class Look
{
    public const float CoverRatio=1.45f;
    // Rows that are not list rows draw no separator and no cell background.
    public static void Bare(UITableViewCell cell)
    {
        cell.BackgroundConfiguration=UIBackgroundConfiguration.ClearConfiguration;
        cell.SelectionStyle=UITableViewCellSelectionStyle.None;
        cell.SeparatorInset=new UIEdgeInsets(0,10000,0,0);
    }
    public static UIImageView CoverView()
    {
        var view=new UIImageView {
            ContentMode=UIViewContentMode.ScaleAspectFill,IsAccessibilityElement=false,TranslatesAutoresizingMaskIntoConstraints=false
        };
        view.Layer.ShadowColor=UIColor.Black.CGColor;
        view.Layer.ShadowOpacity=.22f;
        view.Layer.ShadowRadius=5;
        view.Layer.ShadowOffset=new CGSize(0,3);
        return view;
    }
    public static void Shade(UIImageView view)
    {
        if(view.Bounds.Width<=0) return;
        using var path=UIBezierPath.FromRoundedRect(view.Bounds,6f);
        view.Layer.ShadowPath=path.CGPath;
    }
    // A stack hides a view by shrinking it to nothing, so the fixed width has to give way.
    public static void Size(UIImageView cover,float width)
    {
        var wide=cover.WidthAnchor.ConstraintEqualTo(width);
        wide.Priority=999;
        NSLayoutConstraint.ActivateConstraints([wide,cover.HeightAnchor.ConstraintEqualTo(cover.WidthAnchor,CoverRatio)]);
    }
    // News first, in its own colour and weight, then the usual detail.
    public static NSAttributedString Status(string? badge,string? detail,UIFont? font)
    {
        font??=UI.BodyFont;
        var line=new NSMutableAttributedString(badge??"",new UIStringAttributes {Font=UI.Bold(font),ForegroundColor=UI.Fresh});
        if(detail is {Length:>0}) line.Append(new NSAttributedString((badge is {Length:>0}?" · ":"")+detail,
            new UIStringAttributes {Font=font,ForegroundColor=UI.DetailColor}));
        return line;
    }
    public static UIProgressView Bar()=>new(UIProgressViewStyle.Default) {
        IsAccessibilityElement=false,TranslatesAutoresizingMaskIntoConstraints=false
    };
    public static UIStackView Stack(UILayoutConstraintAxis axis,float spacing,UIStackViewAlignment alignment,params UIView[] views)=>new(views) {
        Axis=axis,Spacing=spacing,Alignment=alignment,TranslatesAutoresizingMaskIntoConstraints=false
    };
    public static void Pin(UIView view,UIView to,float top,float side,float bottom)=>NSLayoutConstraint.ActivateConstraints([
        view.LeadingAnchor.ConstraintEqualTo(to.LeadingAnchor,side),view.TrailingAnchor.ConstraintEqualTo(to.TrailingAnchor,-side),
        view.TopAnchor.ConstraintEqualTo(to.TopAnchor,top),view.BottomAnchor.ConstraintEqualTo(to.BottomAnchor,-bottom)
    ]);
}

// One book in the grid. VoiceOver meets a single button with the same actions as a list row.
[ObjCRuntime.Adopts("AXCustomContentProvider")]
sealed class CoverTile : UIControl
{
    sealed class HoldMenu : UIContextMenuInteractionDelegate
    {
        public Func<UIContextMenuConfiguration?>? Make;
        public override UIContextMenuConfiguration? GetConfigurationForMenu(UIContextMenuInteraction interaction,CGPoint location)=>Make?.Invoke();
    }
    readonly UIImageView cover=Look.CoverView();
    readonly UILabel title=UI.Label(UIFont.PreferredFootnote,lines:2),status=UI.Label(UIFont.PreferredCaption1,UI.DetailColor,1);
    readonly UIButton more=new(UIButtonType.System) {
        ShowsMenuAsPrimaryAction=true,IsAccessibilityElement=false,TintColor=UI.DetailColor,TranslatesAutoresizingMaskIntoConstraints=false
    };
    // UIKit holds the delegate weakly.
    readonly HoldMenu hold=new();
    Action? open;
    public string RowName {get;private set;}="";
    [Export("accessibilityCustomContent")]
    public AXCustomContent[] MoreContent {get;set;}=[];

    public CoverTile() : base(CGRect.Empty)
    {
        TranslatesAutoresizingMaskIntoConstraints=false;
        more.SetImage(UIImage.GetSystemImage("ellipsis"),UIControlState.Normal);
        // "新增 123 章" must stay whole next to the menu button.
        status.AdjustsFontSizeToFitWidth=true;
        status.MinimumScaleFactor=.7f;
        foreach(var view in new UIView[]{cover,title,status,more}) AddSubview(view);
        NSLayoutConstraint.ActivateConstraints([
            cover.LeadingAnchor.ConstraintEqualTo(LeadingAnchor),
            cover.TrailingAnchor.ConstraintEqualTo(TrailingAnchor),
            cover.TopAnchor.ConstraintEqualTo(TopAnchor),
            cover.HeightAnchor.ConstraintEqualTo(cover.WidthAnchor,Look.CoverRatio),
            title.LeadingAnchor.ConstraintEqualTo(LeadingAnchor),
            title.TrailingAnchor.ConstraintEqualTo(TrailingAnchor),
            title.TopAnchor.ConstraintEqualTo(cover.BottomAnchor,9),
            status.LeadingAnchor.ConstraintEqualTo(LeadingAnchor),
            status.TrailingAnchor.ConstraintLessThanOrEqualTo(more.LeadingAnchor),
            status.CenterYAnchor.ConstraintEqualTo(more.CenterYAnchor),
            // The dots line up with the edge of the cover while the touch area stays a full 44 points.
            more.TrailingAnchor.ConstraintEqualTo(TrailingAnchor,12),
            more.WidthAnchor.ConstraintEqualTo(44),
            more.HeightAnchor.ConstraintEqualTo(44),
            more.TopAnchor.ConstraintEqualTo(title.BottomAnchor,-8),
            more.BottomAnchor.ConstraintEqualTo(BottomAnchor)
        ]);
        TouchUpInside+=(_,_)=>open?.Invoke();
        AddInteraction(new UIContextMenuInteraction(hold));
    }
    [Export("accessibilityActivate")]
    public bool ActivateCover()
    {
        if(open==null) return false;
        open();
        return true;
    }
    // The menu button reaches past the edge so that its symbol can align with the cover.
    public override bool PointInside(CGPoint point,UIEvent? uievent)=>base.PointInside(point,uievent) || (!more.Hidden && more.Frame.Contains(point));
    public override bool Highlighted {
        get=>base.Highlighted;
        set { base.Highlighted=value;cover.Alpha=value?.6f:1; }
    }
    public override void LayoutSubviews()
    {
        base.LayoutSubviews();
        Look.Shade(cover);
    }
    public void Show(ListRow? row,float width,string identifier,Action<ListRow>? choose,Action<Page.Option>? run)
    {
        // An empty place keeps its width, otherwise the last covers would grow to fill the line.
        Alpha=row==null?0:1;
        UserInteractionEnabled=row!=null;
        AccessibilityElementsHidden=row==null;
        IsAccessibilityElement=row!=null;
        RowName=row?.FocusKey??"";
        if(row==null) {
            open=null;hold.Make=null;AccessibilityCustomActions=null;MoreContent=[];
            return;
        }
        cover.Image=BookArt.Cover(row.CoverKey??row.Name,row.Name,row.CoverData,width,width*Look.CoverRatio,row.Author??"");
        title.Text=row.Name;
        bool news=row.Badge is {Length:>0};
        status.Text=news?row.Badge:row.Short;
        status.TextColor=news?UI.Fresh:UI.DetailColor;
        status.Font=news?UI.Bold(UIFont.PreferredCaption1):UIFont.PreferredCaption1 ?? UI.BodyFont;
        open=()=>choose?.Invoke(row);
        var options=row.Options??[];
        more.Hidden=options.Length==0 || run==null;
        if(run!=null) more.Menu=Rows.Menu(options,run);
        hold.Make=run==null?null:()=>Rows.ContextMenu(row,run);
        AccessibilityIdentifier=identifier;
        AccessibilityLabel=row.Label??row.Name;
        AccessibilityValue=row.Spoken??row.Detail;
        AccessibilityHint=row.Hint;
        AccessibilityTraits=UIAccessibilityTrait.Button;
        this.SetInputLabels(row.Name);
        AccessibilityCustomActions=run==null?null:options.Select(option=>new UIAccessibilityCustomAction(option.Label,
            (UIAccessibilityCustomActionHandler)(_=>{run(option);return true;}))).ToArray();
        MoreContent=row.Extra?.Select(x=>AXCustomContent.Create(x.Label,x.Value)).ToArray()??[];
    }
}

sealed class CoverGridCell : UITableViewCell
{
    const float Gap=16,Side=14;
    // The menu button of the last cover reaches past the line, and touches there still belong to it.
    sealed class Line(UIView[] views) : UIStackView(views)
    {
        public override bool PointInside(CGPoint point,UIEvent? uievent)=>Bounds.Inset(-Side,0).Contains(point);
    }
    readonly CoverTile[] tiles;
    public CoverGridCell(int columns,string reuse) : base(UITableViewCellStyle.Default,reuse)
    {
        Look.Bare(this);
        IsAccessibilityElement=false;
        tiles=Enumerable.Range(0,columns).Select(_=>new CoverTile()).ToArray();
        var line=new Line(tiles) {
            Axis=UILayoutConstraintAxis.Horizontal,Spacing=Gap,Alignment=UIStackViewAlignment.Top,
            Distribution=UIStackViewDistribution.FillEqually,TranslatesAutoresizingMaskIntoConstraints=false
        };
        ContentView.AddSubview(line);
        // In line with the text of the headers and rows around it.
        Look.Pin(line,ContentView,10,Side,2);
    }
    public void Show(ListRow[] books,double tableWidth,string identifier,Action<ListRow> choose,Action<Page.Option> run)
    {
        float width=(float)Math.Max(60,Math.Floor((tableWidth-40-2*Side-Gap*(tiles.Length-1))/tiles.Length));
        for(int i=0;i<tiles.Length;i++) tiles[i].Show(i<books.Length?books[i]:null,width,$"{identifier}.{i}",choose,run);
    }
    public CoverTile? Tile(string name)=>tiles.FirstOrDefault(x=>x.IsAccessibilityElement && x.RowName==name);
    public string? FocusedName=>tiles.FirstOrDefault(x=>x.AccessibilityElementIsFocused())?.RowName;
    public CoverTile[] Tiles=>tiles.Where(x=>x.IsAccessibilityElement).ToArray();
}

// The book to go on with, larger than the rest of the shelf.
sealed class ContinueCell : UITableViewCell
{
    readonly UIView card=new() {BackgroundColor=UIColor.SecondarySystemBackground,TranslatesAutoresizingMaskIntoConstraints=false};
    readonly UIImageView cover=Look.CoverView();
    readonly UILabel title=UI.Label(UI.Bold(UIFont.PreferredTitle3),lines:3),author=UI.Label(UIFont.PreferredSubheadline,UI.DetailColor),
        status=UI.Label(UIFont.PreferredFootnote,UI.DetailColor);
    readonly UIProgressView bar=Look.Bar();
    public string? FocusKey {get;private set;}
    public ContinueCell(string reuse) : base(UITableViewCellStyle.Default,reuse)
    {
        Look.Bare(this);
        card.Layer.CornerRadius=18;
        ContentView.AddSubview(card);
        var words=Look.Stack(UILayoutConstraintAxis.Vertical,5,UIStackViewAlignment.Fill,title,author,bar,status);
        words.SetCustomSpacing(12,author);
        words.SetCustomSpacing(8,bar);
        var line=Look.Stack(UILayoutConstraintAxis.Horizontal,16,UIStackViewAlignment.Center,cover,words);
        card.AddSubview(line);
        Look.Pin(card,ContentView,4,0,8);
        Look.Pin(line,card,16,16,16);
        Look.Size(cover,84);
    }
    public override void LayoutSubviews()
    {
        base.LayoutSubviews();
        Look.Shade(cover);
    }
    public override void SetHighlighted(bool highlighted,bool animated)
    {
        base.SetHighlighted(highlighted,animated);
        card.Alpha=highlighted?.6f:1;
    }
    public void Show(ListRow row,UITableView table,string identifier)
    {
        FocusKey=row.FocusKey;
        cover.Hidden=UI.Large || table.Bounds.Width<340;
        if(!cover.Hidden) cover.Image=BookArt.Cover(row.CoverKey??row.Name,row.Name,row.CoverData,84,84*Look.CoverRatio,row.Author??"");
        title.Font=UI.Bold(UIFont.PreferredTitle3);
        title.Lines=UI.Large?0:3;
        title.Text=row.Name;
        author.Text=row.Author;
        author.Hidden=string.IsNullOrWhiteSpace(row.Author);
        bar.Hidden=row.Share==null;
        bar.Progress=row.Share??0;
        status.AttributedText=Look.Status(row.Badge,row.Detail,UIFont.PreferredFootnote);
        IsAccessibilityElement=true;
        AccessibilityIdentifier=identifier;
        AccessibilityLabel=row.Label??row.Name;
        AccessibilityValue=row.Spoken??row.Detail;
        AccessibilityTraits=UIAccessibilityTrait.Button;
        this.SetInputLabels(row.Name);
    }
}

// Cover, title and the main command at the top of a book's page.
sealed class BookTopCell : UITableViewCell
{
    readonly UIImageView cover=Look.CoverView();
    readonly UILabel title=UI.Label(UI.Bold(UIFont.PreferredTitle2),align:UITextAlignment.Center),
        author=UI.Label(UIFont.PreferredBody,UI.DetailColor,align:UITextAlignment.Center),
        status=UI.Label(UIFont.PreferredSubheadline,UI.DetailColor,align:UITextAlignment.Center);
    readonly UIProgressView bar=Look.Bar();
    public BookTopCell(string reuse) : base(UITableViewCellStyle.Default,reuse)
    {
        Look.Bare(this);
        IsAccessibilityElement=false;
        ContentView.IsAccessibilityElement=false;
    }
    public void Show(BookTop top,string identifier)
    {
        cover.Image=BookArt.Cover(top.Key,top.Title,top.Cover,150,150*Look.CoverRatio,top.Author);
        // At large text sizes the words need the room.
        cover.Hidden=UI.Large;
        title.Text=top.Title;
        title.IsAccessibilityElement=true;
        title.AccessibilityTraits=UIAccessibilityTrait.Header;
        title.AccessibilityLabel=string.IsNullOrWhiteSpace(top.Author)?top.Title:$"{top.Title}，{top.Author}";
        title.AccessibilityIdentifier=identifier+".title";
        author.Text=top.Author;
        author.Hidden=string.IsNullOrWhiteSpace(top.Author);
        status.Text=top.Status;
        status.IsAccessibilityElement=true;
        status.AccessibilityLabel=top.Status;
        status.AccessibilityIdentifier=identifier+".status";
        bar.Hidden=top.Share==null;
        bar.Progress=top.Share??0;
        var stack=Look.Stack(UILayoutConstraintAxis.Vertical,6,UIStackViewAlignment.Center,cover,title,author,bar,status);
        stack.IsAccessibilityElement=false;
        stack.SetCustomSpacing(20,cover);
        stack.SetCustomSpacing(14,author);
        stack.SetCustomSpacing(8,bar);
        UIView last=status;
        foreach(var (name,symbol,primary,run) in top.Buttons) {
            var button=UI.Pill(name,symbol,primary,run);
            button.AccessibilityIdentifier=identifier+(primary?".primary":".secondary");
            stack.AddArrangedSubview(button);
            stack.SetCustomSpacing(last==status?18:10,last);
            last=button;
            var wide=button.WidthAnchor.ConstraintEqualTo(stack.WidthAnchor);
            wide.Priority=999;
            NSLayoutConstraint.ActivateConstraints([wide,button.WidthAnchor.ConstraintLessThanOrEqualTo(360)]);
        }
        ContentView.AddSubview(stack);
        Look.Pin(stack,ContentView,12,8,16);
        Look.Size(cover,150);
        bar.WidthAnchor.ConstraintEqualTo(160).Active=true;
    }
    public override void LayoutSubviews()
    {
        base.LayoutSubviews();
        Look.Shade(cover);
    }
}

sealed class EmptyCell : UITableViewCell
{
    readonly UIImageView symbol=new() {TintColor=UI.DetailColor,ContentMode=UIViewContentMode.Center,IsAccessibilityElement=false};
    readonly UILabel title=UI.Label(UI.Bold(UIFont.PreferredTitle3),align:UITextAlignment.Center),
        text=UI.Label(UIFont.PreferredBody,UI.DetailColor,align:UITextAlignment.Center);
    public EmptyCell(string reuse) : base(UITableViewCellStyle.Default,reuse)
    {
        Look.Bare(this);
        var stack=Look.Stack(UILayoutConstraintAxis.Vertical,8,UIStackViewAlignment.Center,symbol,title,text);
        stack.SetCustomSpacing(16,symbol);
        ContentView.AddSubview(stack);
        Look.Pin(stack,ContentView,44,20,28);
    }
    public void Show(ListRow row,string identifier)
    {
        symbol.Image=UIImage.GetSystemImage(row.Symbol??"book",UIImageSymbolConfiguration.Create(46,UIImageSymbolWeight.Light));
        title.Text=row.Name;
        text.Text=row.Detail;
        IsAccessibilityElement=true;
        AccessibilityIdentifier=identifier;
        AccessibilityLabel=row.Name;
        AccessibilityValue=row.Detail;
        AccessibilityTraits=UIAccessibilityTrait.StaticText;
    }
}
