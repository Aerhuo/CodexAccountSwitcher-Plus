namespace CodexAccountSwitcher.Core;

public sealed class QuotaWarnings
{
    readonly Dictionary<(Guid,int),(int Stage,DateTimeOffset? Reset)> sent = new();
    int? threshold;
    public void Configure(int? value){
        if(value!=threshold){sent.Clear();threshold=value;}
    }
    public static int Early(int value)=>Math.Min(99,value+5);
    public int Check(Guid id,int minutes,int left,DateTimeOffset? reset,DateTimeOffset now){
        if(threshold is not int limit || limit is <1 or >99 || left is <0 or >100 ||
           minutes<=0 || reset<=now)return 0;
        var key=(id,minutes);
        var last=sent.GetValueOrDefault(key);
        if(last.Reset<=now || (last.Reset==null&&left>Early(limit)))last=default;
        int stage=left<=limit?2:left<=Early(limit)?1:0;
        if(stage<=last.Stage){sent[key]=last;return 0;}
        sent[key]=(stage,reset);
        return stage;
    }
    public static int Seconds(bool active,int remaining,int threshold,int failures){
        if(failures>0)return Math.Min(180,15*(1<<Math.Min(4,failures-1)));
        if(remaining==0)return active?30:90;
        if(remaining<=threshold+15)return active?8:30;
        return active?20:90;
    }
}

