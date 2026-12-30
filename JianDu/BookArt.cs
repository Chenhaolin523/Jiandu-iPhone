using CoreGraphics;
using ImageIO;
using Foundation;
using UIKit;

static class BookTheme
{
    public readonly record struct Palette(
        UIColor Background,
        UIColor Ink,
        UIColor Muted,
        UIColor Rule,
        UIColor Spoken,
        UIUserInterfaceStyle InterfaceStyle);
    // The sentence being read aloud. Body text on each of these stays above 7:1.
    static readonly UIColor LightSpoken=UIColor.FromRGB(255,232,150),DarkSpoken=UIColor.FromRGB(74,60,10);

    // 0: 跟随系统, 1: 浅色, 2: 深色 (OLED), 3: 暖色纸张 (Apple Books Paper)
    public static Palette ForOption(int option) => option switch {
        1 => new(
            UIColor.White,
            UIColor.FromRGB(28,28,30),
            UIColor.FromRGB(110,110,115),
            UIColor.FromRGBA(60,60,67,38),
            LightSpoken,
            UIUserInterfaceStyle.Light),
        2 => new(
            UIColor.FromRGB(14,14,16),
            UIColor.FromRGB(229,229,234),
            UIColor.FromRGB(142,142,147),
            UIColor.FromRGBA(255,255,255,36),
            DarkSpoken,
            UIUserInterfaceStyle.Dark),
        3 => new(
            UIColor.FromRGB(248,241,227),
            UIColor.FromRGB(56,43,31),
            UIColor.FromRGB(124,104,84),
            UIColor.FromRGBA(92,70,48,46),
            UIColor.FromRGB(246,214,130),
            UIUserInterfaceStyle.Light),
        _ => new(
            UIColor.SystemBackground,
            UIColor.Label,
            UI.DetailColor,
            UIColor.Separator,
            UIColor.FromDynamicProvider(traits=>traits.UserInterfaceStyle==UIUserInterfaceStyle.Dark?DarkSpoken:LightSpoken),
            UIUserInterfaceStyle.Unspecified)
    };
}

static class BookArt
{
    static readonly (UIColor Top,UIColor Bottom)[] Swatches=[
        (UIColor.FromRGB(46,79,118),UIColor.FromRGB(30,54,84)),   // Deep slate blue
        (UIColor.FromRGB(145,76,60),UIColor.FromRGB(108,52,40)),  // Warm terracotta
        (UIColor.FromRGB(58,102,84),UIColor.FromRGB(39,72,58)),   // Forest sage
        (UIColor.FromRGB(98,74,116),UIColor.FromRGB(69,50,86)),   // Muted plum
        (UIColor.FromRGB(130,96,54),UIColor.FromRGB(94,67,36)),   // Warm ochre
        (UIColor.FromRGB(48,100,110),UIColor.FromRGB(32,70,78))   // Ocean teal
    ];
    static readonly Dictionary<string,UIImage> cache=[];
    const int MaxCache=60;
    static readonly Dictionary<string,UIImage> tiles=[];

    // White symbol on a coloured square, as in the system settings.
    public static UIImage Tile(string symbol,UIColor colour)
    {
        if(tiles.TryGetValue(symbol,out var hit)) return hit;
        using var renderer=new UIGraphicsImageRenderer(new CGSize(30,30));
        var image=renderer.CreateImage(_=>{
            using var shape=UIBezierPath.FromRoundedRect(new CGRect(0,0,30,30),7f);
            colour.SetFill();
            shape.Fill();
            var glyph=UIImage.GetSystemImage(symbol,UIImageSymbolConfiguration.Create(16,UIImageSymbolWeight.Medium))
                ?.ApplyTintColor(UIColor.White,UIImageRenderingMode.AlwaysOriginal);
            glyph?.Draw(new CGRect((30-glyph.Size.Width)/2,(30-glyph.Size.Height)/2,glyph.Size.Width,glyph.Size.Height));
        });
        return tiles[symbol]=image;
    }

    // Render an Apple Books-style rounded miniature book cover (real cover or tasteful cloth-bound placeholder).
    // The picture data is requested only when the finished cover is not cached yet.
    public static UIImage Cover(string key,string title,Func<byte[]?>? load,float width=44f,float height=60f,string author="")
    {
        string cacheKey=$"{key}\n{title}\n{author}:{width}x{height}";
        if(cache.TryGetValue(cacheKey,out var hit)) return hit;
        if(cache.Count>=MaxCache) cache.Clear();
        var rawCover=load?.Invoke();

        var size=new CGSize(width,height);
        using var renderer=new UIGraphicsImageRenderer(size);
        var image=renderer.CreateImage(ctx=>{
            var bounds=new CGRect(0,0,width,height);
            using var clip=UIBezierPath.FromRoundedRect(bounds,Math.Clamp(width*.07f,4f,8f));
            clip.AddClip();

            UIImage? photo=null;
            if(rawCover is {Length:>0}) {
                using var data=NSData.FromArray(rawCover);
                using var source=CGImageSource.FromData(data);
                if(source is { ImageCount: >0 }) {
                    using var thumb=source.CreateThumbnail(0,new CGImageThumbnailOptions {
                        CreateThumbnailFromImageAlways=true,
                        CreateThumbnailWithTransform=true,
                        MaxPixelSize=(int)Math.Ceiling(Math.Max(width,height)*3)
                    });
                    if(thumb!=null) photo=UIImage.FromImage(thumb);
                }
            }
            if(photo!=null && photo.Size.Width>0 && photo.Size.Height>0) {
                double scale=Math.Max(width/photo.Size.Width,height/photo.Size.Height);
                double drawW=photo.Size.Width*scale;
                double drawH=photo.Size.Height*scale;
                photo.Draw(new CGRect((width-drawW)/2,(height-drawH)/2,drawW,drawH));
                photo.Dispose();
            } else {
                photo?.Dispose();
                int hash=0;
                foreach(char c in title) hash=(hash*31+c)&0x7FFFFFFF;
                var swatch=Swatches[hash%Swatches.Length];
                swatch.Bottom.SetFill();
                ctx.FillRect(bounds);
                using var space=CGColorSpace.CreateDeviceRGB();
                using var gradient=new CGGradient(space,[swatch.Top.CGColor,swatch.Bottom.CGColor]);
                ctx.CGContext.DrawLinearGradient(gradient,new CGPoint(0,0),new CGPoint(0,height),0);

                // Subtle left book-spine crease
                UIColor.FromRGBA(255,255,255,40).SetFill();
                ctx.FillRect(new CGRect(0,0,4.5f,height));
                UIColor.FromRGBA(0,0,0,40).SetFill();
                ctx.FillRect(new CGRect(4.5f,0,0.75f,height));

                // Large covers carry the title itself, small ones only its first character.
                string glyph=FirstGlyph(title);
                if(width>=76) Print(title,author,width,height);
                else if(glyph.Length>0) {
                    var font=UIFont.SystemFontOfSize(Math.Max(14f,width*0.42f),UIFontWeight.Semibold);
                    using var text=new NSString(glyph);
                    var attrs=new UIStringAttributes {
                        Font=font,
                        ForegroundColor=UIColor.FromRGBA(255,255,255,235)
                    };
                    var textSize=text.GetSizeUsingAttributes(attrs);
                    text.DrawString(new CGPoint((width+3f-textSize.Width)/2,(height-textSize.Height)/2),attrs);
                }
            }

            // Crisp hairline border like Apple Books covers
            UIColor.FromRGBA(0,0,0,34).SetStroke();
            clip.LineWidth=1f;
            clip.Stroke();
        });
        cache[cacheKey]=image;
        return image;
    }

    static void Print(string title,string author,float width,float height)
    {
        float size=Math.Clamp(width*.145f,12f,21f),left=width*.12f+4,room=width-left-width*.1f;
        using var middle=new NSMutableParagraphStyle {Alignment=UITextAlignment.Center,LineBreakMode=UILineBreakMode.WordWrap};
        void Write(string text,float points,UIFontWeight weight,float top,float tall,int alpha) {
            int most=Math.Max(2,(int)(room/points))*Math.Max(1,(int)(tall/(points*1.25f)));
            text=text.Trim();
            // Latin letters are about half as wide as the characters this estimate counts.
            if(text.Any(c=>c>0x2E80)) { if(text.Length>most) text=text[..(char.IsLowSurrogate(text[most-1])?most-2:most-1)]+"…"; }
            using var words=new NSString(text);
            words.DrawString(new CGRect(left,top,room,tall),new UIStringAttributes {
                Font=UIFont.SystemFontOfSize(points,weight),ForegroundColor=UIColor.FromRGBA(255,255,255,alpha),ParagraphStyle=middle
            });
        }
        Write(title,size,UIFontWeight.Bold,height*.17f,height*.5f,250);
        UIColor.FromRGBA(255,255,255,120).SetFill();
        UIGraphics.RectFill(new CGRect(left+room*.35f,height*.73f,room*.3f,1));
        if(!string.IsNullOrWhiteSpace(author)) {
            // Mixed Latin and Chinese names often fit even when a character-count estimate clips them.
            using var name=new NSString(author.Trim());
            using var line=new NSMutableParagraphStyle {Alignment=UITextAlignment.Center,LineBreakMode=UILineBreakMode.TailTruncation};
            var attrs=new UIStringAttributes {
                Font=UIFont.SystemFontOfSize(Math.Max(9f,size*.62f)),
                ForegroundColor=UIColor.FromRGBA(255,255,255,225),ParagraphStyle=line
            };
            name.DrawString(new CGRect(left,height*.78f,room,height*.14f),attrs);
        }
    }

    // Call after a book is imported again or removed, since its cover may have changed.
    public static void Forget(string key)
    {
        foreach(var name in cache.Keys.Where(x=>x.StartsWith(key+"\n",StringComparison.Ordinal)).ToArray()) cache.Remove(name);
    }
    static string FirstGlyph(string title)
    {
        if(string.IsNullOrWhiteSpace(title)) return "";
        foreach(char c in title.Trim())
            if(char.IsLetterOrDigit(c)) return c.ToString();
        return System.Globalization.StringInfo.GetNextTextElement(title.Trim());
    }
}
