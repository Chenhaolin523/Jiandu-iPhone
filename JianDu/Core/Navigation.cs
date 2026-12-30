using System.Globalization;
namespace ReadBox;

public enum Jump { Seconds15, Seconds30, Seconds60, Sentence, Paragraph, Chapter, Bookmark }
public readonly record struct Cursor(int Chapter,int Row,int Offset=0);
public record BookMatch(int Chapter,int Row,int Offset,string ChapterTitle,string Sentence,int Score);
public record BookSearchReport(BookMatch[] Matches,int SearchedChapters,int TotalChapters);
public static class PausedAudio
{
    public static TimeSpan? ForegroundTimeout(bool active,bool interrupted,long pausedAtMs,long nowMs)
    {
        if(!active || interrupted || pausedAtMs<=0) return null;
        long elapsed=Math.Max(0,nowMs-pausedAtMs);
        return TimeSpan.FromMilliseconds(Math.Max(0,30*60_000L-elapsed));
    }
}
public static class ReadingNavigation
{
    // Choose a measured paragraph boundary in the overlap of two pages. The coordinates are
    // relative to the reading area, so earlier chapters can change height without moving the target.
    public static int PageAnchor(IReadOnlyList<(double Top,double Bottom)> rows,double height,double distance,bool forward)
    {
        int best=-1;
        double moved=0;
        for(int i=0;i<rows.Count;i++) {
            double travel=forward?rows[i].Top:height-rows[i].Bottom;
            if(travel>=height*.55 && travel<=distance && travel>moved) { best=i;moved=travel; }
        }
        // A single paragraph may fill the whole viewport. In that case scroll inside it.
        return best;
    }
    // The player retains a word offset even after giving up its audio session.
    // A stopped player must not replace a different selection or a newer saved paragraph.
    public static Cursor? AudioCursor(Book reader,Book? audio,Cursor position,bool sessionActive,Cursor expected)
    {
        int c=position.Chapter,r=position.Row;
        if(audio==null || audio.Id!=reader.Id || c<0 || c>=audio.Chapters.Length ||
           c>=reader.Chapters.Length || reader.Chapters[c].Url!=audio.Chapters[c].Url) return null;
        if(!sessionActive && (expected.Chapter!=c || expected.Row!=r)) return null;
        var lines=audio.Chapters[c].Paragraphs;
        if(r<0 || r>=lines.Length || lines[r].Length==0) return null;
        var shown=reader.Chapters[c].Paragraphs;
        if(shown.Length>0 && (r>=shown.Length || shown[r]!=lines[r])) return null;
        int off=Math.Clamp(position.Offset,0,lines[r].Length-1);
        return position with {Offset=Boundary(lines[r],off)};
    }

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
    // The sentence around an offset, as a range that the reader can highlight.
    public static (int Start,int End) SentenceRange(string text,int offset)
    {
        if(text.Length==0) return (0,0);
        int pos=Math.Clamp(offset,0,text.Length-1);
        int start=0,end=text.Length;
        foreach(int at in Sentences(text)) {
            if(at<=pos) start=at;
            else { end=at; break; }
        }
        return (start,end);
    }
    public static string SentenceAt(string text,int offset)
    {
        if(string.IsNullOrWhiteSpace(text)) return "";
        var (start,end)=SentenceRange(text,offset);
        return text[start..end].Trim();
    }
    // The sentence at a place, short enough for a list and for speech.
    public static string Excerpt(string line,int offset,int max=60)
    {
        string text=SentenceAt(line,offset);
        if(text=="") text=line.Trim();
        if(text.Length<=max) return text;
        int cut=char.IsLowSurrogate(text[max])?max-1:max;
        return text[..cut]+"…";
    }
    // "第十二章 回信" is ("第十二章","回信"). A title without a number is counted by its place in the table of contents.
    public static (string Number,string Name) ChapterLabel(string title,int index)
    {
        var own=System.Text.RegularExpressions.Regex.Match(title,
            @"^\s*(第\s*[0-9０-９零〇一二两三四五六七八九十百千万]{1,12}\s*[章回节節话話])([\s、:：.．,，\-—]*)(.*)$",
            System.Text.RegularExpressions.RegexOptions.Singleline,TimeSpan.FromMilliseconds(100));
        string rest=own.Groups[3].Value.Trim();
        // "第三回合开始了" only looks like a number.
        if(own.Success && (rest=="" || own.Groups[2].Length>0 || Import.IsNamedHeading(title))) return (own.Groups[1].Value,rest);
        return ($"第 {index+1} 章",title.Trim());
    }
    public static string Reason(this JumpKind kind)=>kind switch {
        JumpKind.Contents=>"通过目录跳转",JumpKind.Bookmark=>"通过书签跳转",JumpKind.Search=>"通过搜索跳转",
        JumpKind.Paragraph=>"通过段落编号跳转",JumpKind.Timer=>"定时开始处",_=>"上次阅读到"
    };
    static bool TryFuzzyMatch(ReadOnlySpan<char> text,string needle,out int startIndex,out int score)
    {
        startIndex=-1;score=0;
        if(needle.Length<2 || text.Length<needle.Length) return false;
        int maxSpan=Math.Max(18,needle.Length*4);
        int bestSpan=int.MaxValue,bestStart=-1;
        char first=char.ToLowerInvariant(needle[0]);
        for(int i=0;i<=text.Length-needle.Length;i++) {
            if(char.ToLowerInvariant(text[i])!=first) continue;
            int pos=i+1,matched=1;
            int limit=Math.Min(text.Length,i+maxSpan);
            while(pos<limit && matched<needle.Length) {
                if(char.ToLowerInvariant(text[pos])==char.ToLowerInvariant(needle[matched])) matched++;
                pos++;
            }
            if(matched==needle.Length) {
                int span=pos-i;
                if(span<bestSpan) { bestSpan=span; bestStart=i; }
                if(span==needle.Length) break;
            }
        }
        if(bestStart<0) return false;
        startIndex=bestStart;
        int gaps=bestSpan-needle.Length;
        score=Math.Max(30,70-gaps*2);
        return true;
    }
    // One destination per matching sentence. Keep the scan in reading order within each rank.
    public static BookSearchReport SearchBook(Book book,string query,Func<int,string[]?>? readChapter=null,CancellationToken ct=default)
    {
        string trimmed=(query??"").Trim();
        if(trimmed.Length==0) return new([],0,book.Chapters.Length);
        var tokens=trimmed.Split([' ','\t','\u3000'],StringSplitOptions.RemoveEmptyEntries);
        string compact=string.Concat(tokens);
        var ranked=new List<BookMatch>?[101];
        int searched=0,count=0;
        for(int c=0;c<book.Chapters.Length;c++) {
            ct.ThrowIfCancellationRequested();
            var chapter=book.Chapters[c];
            var lines=chapter.Paragraphs;
            if(lines.Length==0 && readChapter!=null) lines=readChapter(c)??[];
            if(lines.Length==0) continue;
            searched++;
            for(int r=0;r<lines.Length;r++) {
                ct.ThrowIfCancellationRequested();
                string line=lines[r];
                if(tokens.Length==1 && line.Length<compact.Length) continue;
                int start=0;
                foreach(int end in Sentences(line)) {
                    if(end==0) continue;
                    MatchSentence(start,end);
                    start=end;
                }
                MatchSentence(start,line.Length);
                void MatchSentence(int begin,int end)
                {
                    var sentence=line.AsSpan(begin,end-begin);
                    if(sentence.Length<compact.Length && tokens.Length==1) return;
                    int at=sentence.IndexOf(trimmed.AsSpan(),StringComparison.OrdinalIgnoreCase);
                    int score=100;
                    if(at<0 && tokens.Length>1) {
                        int first=sentence.Length;
                        foreach(string token in tokens) {
                            int pos=sentence.IndexOf(token.AsSpan(),StringComparison.OrdinalIgnoreCase);
                            if(pos<0) { first=-1; break; }
                            first=Math.Min(first,pos);
                        }
                        at=first;
                        score=85;
                    }
                    if(at<0 && !TryFuzzyMatch(sentence,compact,out at,out score)) return;
                    (ranked[score]??=[]).Add(new(c,r,begin+at,chapter.Title,
                        (begin==0 && end==line.Length ? line : sentence.ToString()).Trim(),score));
                    count++;
                }
            }
        }
        ct.ThrowIfCancellationRequested();
        var hits=new BookMatch[count];
        int dest=0;
        for(int i=ranked.Length-1;i>=0;i--) {
            if(ranked[i] is not {} bucket) continue;
            bucket.CopyTo(hits,dest);
            dest+=bucket.Count;
        }
        return new(hits,searched,book.Chapters.Length);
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