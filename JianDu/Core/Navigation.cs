using System.Globalization;
namespace ReadBox;

public enum Jump { Seconds15, Seconds30, Seconds60, Sentence, Paragraph, Chapter, Bookmark }
public readonly record struct Cursor(int Chapter,int Row,int Offset=0);
public static class ReadingNavigation
{
    public static int Seconds(this Jump unit)=>unit switch {
        Jump.Seconds15=>15,Jump.Seconds30=>30,Jump.Seconds60=>60,_=>0
    };
    static double Weight(char c)=>char.IsLowSurrogate(c)?0:char.IsWhiteSpace(c)?.25:
        "，。！？；：,.!?;:".Contains(c)?1.8:char.IsAsciiLetter(c)?.4:1;
    public static double Length(ReadOnlySpan<char> text)
    {
        double total=0;
        for(int i=0;i<text.Length;i++) total+=Weight(text[i]);
        return total;
    }
    static int Boundary(string text,int offset)
    {
        if(offset<=0) return 0;
        var starts=StringInfo.ParseCombiningCharacters(text);
        int i=Array.BinarySearch(starts,offset);
        return starts[i<0?~i-1:i];
    }
    static IEnumerable<int> Sentences(string text)
    {
        yield return 0;
        for(int i=0;i<text.Length;i++) {
            if(!"。！？!?…；;.".Contains(text[i]) || (text[i]=='.' && i+1<text.Length && char.IsDigit(text[i+1]))) continue;
            while(i+1<text.Length && ("。！？!?…；;.\"'”’」』）》".Contains(text[i+1]) || char.IsWhiteSpace(text[i+1]))) i++;
            if(i+1<text.Length) yield return i+1;
        }
    }
    public static string SentenceAt(string text,int offset)
    {
        if(string.IsNullOrWhiteSpace(text)) return "";
        int pos=Math.Clamp(offset,0,text.Length-1);
        int start=0,end=text.Length;
        foreach(int at in Sentences(text)) {
            if(at<=pos) start=at;
            else { end=at; break; }
        }
        return text[start..end].Trim();
    }
    public static async Task<Cursor?> Move(Cursor from,Jump unit,bool forward,int count,
        Func<int,Task<string[]>> load,IEnumerable<Mark> marks,double unitsPerSecond,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        int step=forward?1:-1,c=from.Chapter,r=from.Row,x=from.Offset;
        if(unit==Jump.Chapter) return c+step>=0 && c+step<count?new(c+step,0):null;
        if(unit==Jump.Bookmark) {
            var ordered=marks.Where(m=>m.Chapter>=0 && m.Chapter<count && m.Row>=0)
                .OrderBy(m=>m.Chapter).ThenBy(m=>m.Row);
            foreach(var mark in forward?ordered.AsEnumerable():ordered.Reverse()) {
                if((mark.Chapter,mark.Row).CompareTo((c,r))*step<=0) continue;
                if(mark.Row<(await load(mark.Chapter)).Length) return new(mark.Chapter,mark.Row);
            }
            return null;
        }
        double left=unit.Seconds()*Math.Clamp(unitsPerSecond,1,40);
        bool first=true;
        while(true) {
            ct.ThrowIfCancellationRequested();
            var lines=await load(c);
            if(lines.Length==0) throw new InvalidDataException("章节没有正文。");
            if(r<0) r=lines.Length-1;
            var line=lines[r];
            if(unit==Jump.Paragraph && !first) return new(c,r);
            if(unit==Jump.Sentence) {
                var stops=Sentences(line);
                if(forward) {
                    foreach(int at in stops) if(!first || at>x) return new(c,r,at);
                } else {
                    int start=first?stops.Last(at=>at<=x):stops.Last();
                    int previous=stops.LastOrDefault(at=>at<start,-1);
                    if(!first || x>start) return new(c,r,start);
                    if(previous>=0) return new(c,r,previous);
                }
            }
            if(unit.Seconds()!=0) {
                if(!first && left<=0) return new(c,r,forward?0:Boundary(line,line.Length-1));
                int i=first?Math.Clamp(x,0,line.Length):forward?0:line.Length;
                while(forward?i<line.Length:i>0) {
                    if(!forward) i--;
                    left-=Weight(line[i]);
                    if(forward) i++;
                    if(left<=0 && i<line.Length) return new(c,r,Boundary(line,i));
                }
                left-=1;
            }
            first=false;
            r+=step;
            if(r>=0 && r<lines.Length) continue;
            if(c+step<0 || c+step>=count) {
                if(unit.Seconds()==0) return null;
                var edge=forward?new Cursor(c,lines.Length-1,Boundary(line,line.Length-1)):new Cursor(c,0);
                return edge==from?null:edge;
            }
            c+=step;r=forward?0:-1;
        }
    }
}