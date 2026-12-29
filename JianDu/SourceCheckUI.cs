using CoreGraphics;
using Foundation;
using UIKit;
using ReadBox;
using static State;

sealed class SourceCheckSheet : UIViewController
{
    readonly UILabel titleLabel=new() {
        Text="正在检查所有书源可用性",
        Font=UIFont.PreferredHeadline ?? UI.BodyFont,
        TextColor=UIColor.Label,
        Lines=0,
        TextAlignment=UITextAlignment.Center,
        AdjustsFontForContentSizeCategory=true,
        IsAccessibilityElement=true,
        AccessibilityTraits=UIAccessibilityTrait.Header,
        TranslatesAutoresizingMaskIntoConstraints=false
    };
    readonly UIProgressView progressBar=new(UIProgressViewStyle.Default) {
        Progress=0,
        IsAccessibilityElement=true,
        AccessibilityLabel="检查进度",
        TranslatesAutoresizingMaskIntoConstraints=false
    };
    readonly UILabel countLabel=new() {
        Font=UIFont.PreferredBody ?? UI.BodyFont,
        TextColor=UIColor.Label,
        TextAlignment=UITextAlignment.Center,
        AdjustsFontForContentSizeCategory=true,
        IsAccessibilityElement=false,
        TranslatesAutoresizingMaskIntoConstraints=false
    };
    readonly UILabel hintLabel=new() {
        Text="正在检测规则完整性与入口响应，请稍候",
        Font=UIFont.PreferredFootnote ?? UI.BodyFont,
        TextColor=UIColor.SecondaryLabel,
        Lines=0,
        TextAlignment=UITextAlignment.Center,
        AdjustsFontForContentSizeCategory=true,
        IsAccessibilityElement=true,
        TranslatesAutoresizingMaskIntoConstraints=false
    };
    readonly UIButton cancelButton;
    readonly CancellationTokenSource cts;
    readonly int total;
    int displayed;

    public SourceCheckSheet(int totalCount,CancellationTokenSource cancellation)
    {
        total=Math.Max(1,totalCount);
        cts=cancellation;
        ModalPresentationStyle=UIModalPresentationStyle.PageSheet;
        ModalInPresentation=true;
        if(SheetPresentationController is {} sheet) {
            sheet.Detents=UI.Large
                ? [UISheetPresentationControllerDetent.CreateLargeDetent()]
                : [UISheetPresentationControllerDetent.CreateMediumDetent(),UISheetPresentationControllerDetent.CreateLargeDetent()];
            sheet.PrefersGrabberVisible=true;
            sheet.PreferredCornerRadius=20;
        }
        var cfg=UIButtonConfiguration.GrayButtonConfiguration;
        cfg.Title="取消";
        cfg.CornerStyle=UIButtonConfigurationCornerStyle.Medium;
        cancelButton=new UIButton(UIButtonType.System) {
            Configuration=cfg,
            TranslatesAutoresizingMaskIntoConstraints=false,
            AccessibilityLabel="取消检查",
            AccessibilityIdentifier="sourcecheck.cancel"
        };
        cancelButton.TouchUpInside+=(_,_)=>Cancel();
    }

    void Cancel()
    {
        if(!cancelButton.Enabled) return;
        cancelButton.Enabled=false;
        cts.Cancel();
    }

    public override bool AccessibilityPerformEscape()
    {
        Cancel();
        return true;
    }

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        View!.BackgroundColor=UIColor.SystemBackground;
        Update(0,total);

        View.AccessibilityViewIsModal=true;
        var scroll=new UIScrollView {TranslatesAutoresizingMaskIntoConstraints=false};
        View.AddSubview(scroll);
        var stack=new UIStackView([titleLabel,progressBar,countLabel,hintLabel]) {
            Axis=UILayoutConstraintAxis.Vertical,
            Alignment=UIStackViewAlignment.Fill,
            Spacing=14,
            TranslatesAutoresizingMaskIntoConstraints=false
        };
        stack.SetCustomSpacing(8,progressBar);
        scroll.AddSubview(stack);
        View.AddSubview(cancelButton);
        var safe=View.SafeAreaLayoutGuide;
        var content=scroll.ContentLayoutGuide;
        NSLayoutConstraint.ActivateConstraints([
            scroll.TopAnchor.ConstraintEqualTo(safe.TopAnchor,18),
            scroll.LeadingAnchor.ConstraintEqualTo(safe.LeadingAnchor,24),
            scroll.TrailingAnchor.ConstraintEqualTo(safe.TrailingAnchor,-24),
            scroll.BottomAnchor.ConstraintEqualTo(cancelButton.TopAnchor,-12),
            stack.WidthAnchor.ConstraintEqualTo(scroll.FrameLayoutGuide.WidthAnchor),
            stack.LeadingAnchor.ConstraintEqualTo(content.LeadingAnchor),
            stack.TrailingAnchor.ConstraintEqualTo(content.TrailingAnchor),
            stack.TopAnchor.ConstraintEqualTo(content.TopAnchor,8),
            stack.BottomAnchor.ConstraintEqualTo(content.BottomAnchor,-8),
            cancelButton.LeadingAnchor.ConstraintEqualTo(scroll.LeadingAnchor),
            cancelButton.TrailingAnchor.ConstraintEqualTo(scroll.TrailingAnchor),
            cancelButton.BottomAnchor.ConstraintEqualTo(safe.BottomAnchor,-12),
            cancelButton.HeightAnchor.ConstraintGreaterThanOrEqualTo(44)
        ]);
    }

    public void Update(int done,int count)
    {
        if(done<displayed) return;
        displayed=done;
        int safeTotal=Math.Max(1,count);
        float fraction=Math.Clamp((float)done/safeTotal,0f,1f);
        progressBar.SetProgress(fraction,animated:false);
        string text=$"{done}/{safeTotal}";
        progressBar.AccessibilityValue=text;
        countLabel.Text=text;
        countLabel.AccessibilityLabel=$"已完成 {done} / {safeTotal}";
    }
}

sealed class SourceCheckDetailPage : UITableViewController
{
    readonly List<SourceCheck> items;
    readonly List<(string Title,List<int> Indices)> groups=[];
    readonly HashSet<string> selectedUrls=[];
    readonly Action onMutated;
    readonly UIBarButtonItem selectAllButton,deleteButton;
    CancellationTokenSource? activeCheck;

    public SourceCheckDetailPage(IEnumerable<SourceCheck> results,Action mutated) : base(UITableViewStyle.InsetGrouped)
    {
        Title="书源检查明细";
        HidesBottomBarWhenPushed=true;
        items=results.ToList();
        onMutated=mutated;
        selectAllButton=new UIBarButtonItem("全选",UIBarButtonItemStyle.Plain,(_,_)=>ToggleSelectAll()) {
            AccessibilityIdentifier="sourcecheck.selectall"
        };
        deleteButton=new UIBarButtonItem("删除",UIBarButtonItemStyle.Plain,(_,_)=>DeleteSelected()) {
            TintColor=UIColor.SystemRed,
            AccessibilityIdentifier="sourcecheck.delete"
        };
        var gap=new UIBarButtonItem(UIBarButtonSystemItem.FlexibleSpace);
        ToolbarItems=[selectAllButton,gap,deleteButton];
        RebuildGroups();
    }

    void RebuildGroups()
    {
        groups.Clear();
        (SourceStatus Status,string Title)[] order=[
            (SourceStatus.Invalid,"无效书源"),
            (SourceStatus.Review,"待复查书源"),
            (SourceStatus.Disabled,"已停用书源"),
            (SourceStatus.Reachable,"可访问书源")
        ];
        foreach(var (status,title) in order) {
            var list=new List<int>();
            for(int i=0;i<items.Count;i++) if(items[i].Status==status) list.Add(i);
            if(list.Count>0) groups.Add(($"{title}（{list.Count}）",list));
        }
    }
    void ReloadAll() { RebuildGroups(); UpdateToolbar(); TableView.ReloadData(); }
    int IndexAt(NSIndexPath path)=>groups[path.Section].Indices[path.Row];

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        TableView.AccessibilityCustomRotors=[
            UI.HeadingRotor(TableView,()=>groups.Count,s=>s>=0 && s<groups.Count)
        ];
    }
    public override void ViewWillAppear(bool animated)
    {
        base.ViewWillAppear(animated);
        NavigationController?.SetToolbarHidden(false,false);
        UI.Layout(TableView);
        ReloadAll();
    }
    public override void ViewWillDisappear(bool animated)
    {
        activeCheck?.Cancel();
        base.ViewWillDisappear(animated);
    }

    static string StatusLabel(SourceStatus status)=>status switch {
        SourceStatus.Reachable=>"可访问",
        SourceStatus.Invalid=>"无效",
        SourceStatus.Review=>"待复查",
        SourceStatus.Disabled=>"已停用",
        _=>""
    };

    void UpdateToolbar()
    {
        bool allSelected=items.Count>0 && selectedUrls.Count==items.Count;
        selectAllButton.Title=allSelected?"取消全选":"全选";
        selectAllButton.Enabled=items.Count>0;
        deleteButton.Title=selectedUrls.Count>0?$"删除 ({selectedUrls.Count})":"删除";
        deleteButton.Enabled=selectedUrls.Count>0;
    }

    void ToggleSelectAll()
    {
        if(items.Count==0) return;
        if(selectedUrls.Count==items.Count) {
            selectedUrls.Clear();
            UI.Say("已取消全选");
        } else {
            foreach(var item in items) selectedUrls.Add(item.Source.Url);
            UI.Say($"已全选 {items.Count} 个书源");
        }
        UI.Haptic();
        UpdateToolbar();
        TableView.ReloadData();
    }

    void DeleteSelected()
    {
        if(selectedUrls.Count==0) return;
        int count=selectedUrls.Count;
        this.Ask($"删除选中的 {count} 个书源？","删除后对应书籍未缓存的章节将无法加载。","删除",()=>{
            activeCheck?.Cancel();
            int removed=Db.RemoveCheckedSources(items.Where(x=>selectedUrls.Contains(x.Source.Url)));
            var remaining=Db.Sources().ToDictionary(s=>s.Url);
            items.RemoveAll(x=>!remaining.ContainsKey(x.Source.Url));
            for(int i=0;i<items.Count;i++) {
                var changed=remaining[items[i].Source.Url];
                if(changed.Json!=items[i].Source.Json)
                    items[i]=new SourceCheck(changed,SourceStatus.Review,"书源已修改，请重新检查");
            }
            selectedUrls.Clear();
            onMutated();
            ReloadAll();
            if(removed>0) UI.SuccessHaptic();
            UI.Say($"已删除 {removed} 个书源"+(count>removed?"，已跳过更改的书源":""));
        },true);
    }

    async void RecheckSingle(int index)
    {
        if(index<0 || index>=items.Count) return;
        var current=items[index];
        var freshSource=Db.Sources().FirstOrDefault(s=>s.Url==current.Source.Url) ?? current.Source;
        activeCheck?.Cancel();
        using var request=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        activeCheck=request;
        var ct=request.Token;
        NavigationItem.Prompt=$"正在检查 {freshSource.Name}";
        UI.Say($"正在检查 {freshSource.Name}");
        try {
            var updated=await Web.CheckOne(freshSource,ct);
            if(ct.IsCancellationRequested) return;
            int idx=items.FindIndex(x=>x.Source.Url==freshSource.Url);
            if(idx>=0) items[idx]=updated;
            ReloadAll();
            UI.SuccessHaptic();
            UI.Say($"{freshSource.Name}，{StatusLabel(updated.Status)}，{updated.Reason}");
        } catch(OperationCanceledException) {}
        catch(Exception ex) { this.Notice("检查失败",ex.Message); }
        finally {
            if(activeCheck==request) { activeCheck=null; NavigationItem.Prompt=null; }
        }
    }

    void ToggleDisableSingle(int index)
    {
        if(index<0 || index>=items.Count) return;
        var current=items[index];
        var fresh=Db.Sources().FirstOrDefault(s=>s.Url==current.Source.Url) ?? current.Source;
        activeCheck?.Cancel();
        var toggled=fresh.Toggle();
        Db.SaveSources([toggled]);
        items[index]=toggled.Enabled
            ? new SourceCheck(toggled,SourceStatus.Review,"已重新启用，可单独检查可用性")
            : new SourceCheck(toggled,SourceStatus.Disabled,"已停用");
        onMutated();
        ReloadAll();
        UI.Haptic();
        UI.Say(toggled.Enabled?$"已启用{toggled.Name}":$"已停用{toggled.Name}");
    }

    void DeleteSingle(int index)
    {
        if(index<0 || index>=items.Count) return;
        var src=items[index].Source;
        this.Ask($"删除书源「{src.Name}」？","尚未缓存的章节将无法加载。","删除",()=>{
            activeCheck?.Cancel();
            Db.RemoveSource(src.Url);
            selectedUrls.Remove(src.Url);
            items.RemoveAll(x=>x.Source.Url==src.Url);
            onMutated();
            ReloadAll();
            UI.SuccessHaptic();
            UI.Say($"已删除{src.Name}");
        },true);
    }

    public override nint NumberOfSections(UITableView table)=>Math.Max(1,groups.Count);
    public override nint RowsInSection(UITableView table,nint section)=>
        groups.Count==0 ? 1 : groups[(int)section].Indices.Count;
    public override nfloat GetHeightForHeader(UITableView table,nint section)=>
        groups.Count==0 ? 0.01f : UITableView.AutomaticDimension;
    public override nfloat EstimatedHeightForHeader(UITableView table,nint section)=>
        groups.Count==0 ? 0.01f : 44;
    public override UIView GetViewForHeader(UITableView table,nint section)
    {
        if(groups.Count==0) return null!;
        var header=table.DequeueReusableHeaderFooterView("header") as SectionHeaderView
            ?? new SectionHeaderView(new NSString("header"));
        header.Configure(groups[(int)section].Title,$"sourcecheck.header.{section}",(int)section);
        return header;
    }

    public override UITableViewCell GetCell(UITableView table,NSIndexPath path)
    {
        var cell=table.DequeueReusableCell("checkrow") ?? new UITableViewCell(UITableViewCellStyle.Default,"checkrow");
        if(groups.Count==0) {
            cell.ContentConfiguration=UI.Text("没有书源检查记录");
            cell.Accessory=UITableViewCellAccessory.None;
            cell.SelectionStyle=UITableViewCellSelectionStyle.None;
            cell.IsAccessibilityElement=true;
            cell.AccessibilityLabel="没有书源检查记录";
            cell.AccessibilityValue=null;
            cell.AccessibilityTraits=UIAccessibilityTrait.StaticText;
            cell.AccessibilityCustomActions=null;
            return cell;
        }
        int idx=IndexAt(path);
        var item=items[idx];
        bool isSelected=selectedUrls.Contains(item.Source.Url);
        string detail=$"{StatusLabel(item.Status)} · {item.Reason}";
        cell.ContentConfiguration=UI.Text(item.Source.Name,detail);
        cell.Accessory=isSelected?UITableViewCellAccessory.Checkmark:UITableViewCellAccessory.None;
        cell.SelectionStyle=UITableViewCellSelectionStyle.Default;
        cell.IsAccessibilityElement=true;
        cell.AccessibilityLabel=item.Source.Name;
        cell.AccessibilityValue=detail;
        cell.AccessibilityHint="轻点选中或取消选中，上下轻扫选择单独操作";
        cell.AccessibilityTraits=isSelected
            ? UIAccessibilityTrait.Button|UIAccessibilityTrait.Selected
            : UIAccessibilityTrait.Button;
        cell.AccessibilityCustomActions=[
            new UIAccessibilityCustomAction("检查可用性",(UIAccessibilityCustomActionHandler)(_=>{RecheckSingle(idx);return true;})),
            new UIAccessibilityCustomAction(item.Source.Enabled?"停用":"启用",(UIAccessibilityCustomActionHandler)(_=>{ToggleDisableSingle(idx);return true;})),
            new UIAccessibilityCustomAction("删除",(UIAccessibilityCustomActionHandler)(_=>{DeleteSingle(idx);return true;}))
        ];
        return cell;
    }

    public override UIContextMenuConfiguration? GetContextMenuConfiguration(UITableView table,NSIndexPath path,CGPoint point)
    {
        if(groups.Count==0 || path.Section>=groups.Count || path.Row>=groups[path.Section].Indices.Count) return null;
        int idx=IndexAt(path);
        var src=items[idx].Source;
        var del=UIAction.Create("删除",UIImage.GetSystemImage("trash"),null,_=>BeginInvokeOnMainThread(()=>DeleteSingle(idx)));
        del.Attributes=UIMenuElementAttributes.Destructive;
        return UIContextMenuConfiguration.Create(null,null,_=>UIMenu.Create([
            UIAction.Create("检查可用性",UIImage.GetSystemImage("checkmark.shield"),null,_=>BeginInvokeOnMainThread(()=>RecheckSingle(idx))),
            UIAction.Create(src.Enabled?"停用":"启用",UIImage.GetSystemImage(src.Enabled?"pause.circle":"play.circle"),null,_=>BeginInvokeOnMainThread(()=>ToggleDisableSingle(idx))),
            del
        ]));
    }

    public override void RowSelected(UITableView table,NSIndexPath path)
    {
        table.DeselectRow(path,true);
        if(groups.Count==0 || path.Section>=groups.Count || path.Row>=groups[path.Section].Indices.Count) return;
        var url=items[IndexAt(path)].Source.Url;
        bool nowSelected;
        if(!selectedUrls.Add(url)) { selectedUrls.Remove(url); nowSelected=false; }
        else nowSelected=true;
        UI.Haptic();
        UpdateToolbar();
        table.ReloadRows([path],UITableViewRowAnimation.None);
        UI.Say(nowSelected?"已选中":"已取消选中");
    }
}
