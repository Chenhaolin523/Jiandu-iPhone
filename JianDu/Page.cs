using Foundation;
using UIKit;
using UniformTypeIdentifiers;

static class UI
{
    public static UIFont BodyFont => UIFont.PreferredBody ?? UIFont.SystemFontOfSize(17)!;
    public static bool Animate => !UIAccessibility.IsReduceMotionEnabled;
    public static void Say(string text) => UIAccessibility.PostNotification(UIAccessibilityPostNotification.Announcement,new NSString(text));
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
    public static void Focus(UITableView table,int index)
    {
        var path = NSIndexPath.FromRowSection(index,0);
        table.ScrollToRow(path,UITableViewScrollPosition.Top,false);
        table.LayoutIfNeeded();
        if (UIAccessibility.IsVoiceOverRunning && table.CellAt(path) is { } cell)
            UIAccessibility.PostNotification(UIAccessibilityPostNotification.LayoutChanged,cell);
    }
    public static UIListContentConfiguration Text(string title,string? detail=null)
    {
        var content = UIListContentConfiguration.SubtitleCellConfiguration;
        content.Text=title;
        content.TextProperties.Font=BodyFont;
        content.TextProperties.NumberOfLines=0;
        content.TextProperties.AdjustsFontForContentSizeCategory=true;
        content.SecondaryText=detail;
        content.SecondaryTextProperties.Font=UIFont.PreferredSubheadline ?? BodyFont;
        content.SecondaryTextProperties.NumberOfLines=0;
        content.SecondaryTextProperties.AdjustsFontForContentSizeCategory=true;
        content.SecondaryTextProperties.Color=UIColor.Label;
        content.DirectionalLayoutMargins=new NSDirectionalEdgeInsets(14,16,14,16);
        return content;
    }
}

class Page : UITableViewController
{
    record Item(string Name,Action? Run,string? Detail,byte[]? Cover,bool Selected,bool Heading);
    readonly List<Item> items=[];
    readonly Action<Page> build;
    CancellationTokenSource? busy;
    public Page(string title,Action<Page> contents) : base(UITableViewStyle.InsetGrouped)
    {
        Title=title;
        build=contents;
        NavigationItem.BackButtonTitle="返回";
    }
    public void Add(string name,Action? run=null,string? detail=null,byte[]? cover=null,bool selected=false)
        => items.Add(new(name,run,detail,cover,selected,false));
    public void Header(string name) => items.Add(new(name,null,null,null,false,true));
    public override void ViewWillAppear(bool animated)
    {
        base.ViewWillAppear(animated);
        NavigationController?.SetToolbarHidden(true,false);
        Refresh();
    }
    public override void ViewDidDisappear(bool animated)
    {
        base.ViewDidDisappear(animated);
        if (IsMovingFromParentViewController || NavigationController?.TopViewController != this || TabBarController?.SelectedViewController!=NavigationController) busy?.Cancel();
    }
    public void Refresh()
    {
        items.Clear();
        try { build(this); } catch (Exception ex) { Add("无法载入",null,ex.Message); }
        if (items.Count==0) Add("暂无内容");
        TableView.ReloadData();
    }
    public void Back() => NavigationController?.PopViewController(UI.Animate);
    public override nint RowsInSection(UITableView table,nint section) => items.Count;
    public override UITableViewCell GetCell(UITableView table,NSIndexPath path)
    {
        var item=items[path.Row];
        var cell=table.DequeueReusableCell("choice") ?? new UITableViewCell(UITableViewCellStyle.Default,"choice");
        var content=UI.Text(item.Name,item.Detail);
        if (item.Heading) content.TextProperties.Font=UIFont.PreferredHeadline ?? UI.BodyFont;
        if (item.Cover is {Length:>0} cover && UI.BodyFont.PointSize < 26) {
            using var data = NSData.FromArray(cover);
            content.Image=UIImage.LoadFromData(data);
            content.ImageProperties.MaximumSize=new CoreGraphics.CGSize(48,64);
        }
        cell.ContentConfiguration=content;
        cell.Accessory=item.Selected? UITableViewCellAccessory.Checkmark : UITableViewCellAccessory.None;
        cell.SelectionStyle=item.Run == null ? UITableViewCellSelectionStyle.None : UITableViewCellSelectionStyle.Default;
        cell.IsAccessibilityElement=true;
        cell.AccessibilityLabel=item.Name;
        cell.AccessibilityValue=item.Detail;
        cell.AccessibilityTraits=(item.Heading ? UIAccessibilityTrait.Header : item.Run == null ?
            UIAccessibilityTrait.StaticText : UIAccessibilityTrait.Button) | (item.Selected?UIAccessibilityTrait.Selected:0);
        return cell;
    }
    public override void RowSelected(UITableView table,NSIndexPath path)
    {
        table.DeselectRow(path,false);
        try { items[path.Row].Run?.Invoke(); } catch (Exception ex) { this.Notice("操作未完成",ex.Message); }
    }
    public async void Work(string status,Func<CancellationToken,Task> action)
    {
        if (busy!=null) { UI.Say("已有任务正在处理"); return; }
        using var task = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        busy=task;
        var old=NavigationItem.RightBarButtonItem;
        NavigationItem.RightBarButtonItem=new UIBarButtonItem("取消",UIBarButtonItemStyle.Plain,(_,_)=>task.Cancel());
        NavigationItem.Prompt=status;
        UI.Say(status);
        try { await action(task.Token); }
        catch (OperationCanceledException) { UI.Say("操作已取消或超时"); }
        catch (Exception ex) { this.Notice("操作未完成",ex.Message); }
        finally { busy=null; NavigationItem.RightBarButtonItem=old; NavigationItem.Prompt=null; }
    }
    public void Pick(bool books,Func<string,CancellationToken,Task> selected,bool backup=false)
    {
        UTType[] types=backup?[UTTypes.Zip]:books?[UTTypes.PlainText,UTTypes.Epub]:[UTTypes.Json,UTTypes.PlainText];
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
