using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace CodexTracker.Tray;

internal sealed record CloudTask(string Id,string? Environment,string? Status);
internal sealed record CloudMatch(CloudTask? Task=null,bool Ambiguous=false,bool Unverified=false)
{
    internal bool BlocksLocal=>Task!=null || Ambiguous || Unverified;
}

internal sealed class CloudIndex
{
    readonly Dictionary<string,CloudTask> byId=new(StringComparer.Ordinal);
    readonly Dictionary<string,List<CloudTask>> byTitle=new(StringComparer.Ordinal);
    readonly HashSet<string> uncertainTitles=new(StringComparer.Ordinal);
    bool partial;
    internal static readonly CloudIndex Empty=new();
    internal static string? TaskId(string? value)=>value is {Length:39} && value.StartsWith("task_e_",StringComparison.Ordinal) &&
        value.AsSpan(7).IndexOfAnyExcept("0123456789abcdef")<0?value:null;
    internal static string? LinkId(string? value)
    {
        if(!Uri.TryCreate(value,UriKind.Absolute,out var link) || !link.IsDefaultPort || link.UserInfo.Length!=0)return null;
        string path=link.AbsolutePath;
        if(link.Scheme=="https" && link.Host=="chatgpt.com" && path.StartsWith("/codex/tasks/",StringComparison.Ordinal))
            return TaskId(path["/codex/tasks/".Length..].TrimEnd('/'));
        if(link.Scheme=="codex" && link.Host=="threads")return TaskId(path.Trim('/'));
        if(link.Scheme=="app" && link.Host=="-" && path.StartsWith("/remote/",StringComparison.Ordinal))
            return TaskId(path["/remote/".Length..]);
        return null;
    }

    internal CloudMatch Match(ChatRow row,TitleCatalog? catalog,bool duplicateRow)
    {
        if(row.TaskId is {} id)return new(byId.GetValueOrDefault(id)??new(id,null,null));
        if(row.SelectedIdentity!=null){
            if(row.Current && row.SelectedIdentity.Host==DesktopRoute.CloudTaskHost){
                if(byId.TryGetValue(row.SelectedIdentity.Id,out var selected) &&
                    byTitle.TryGetValue(row.Name,out var candidates) && candidates.Contains(selected))return new(selected);
                return new(Unverified:true);
            }
            if(catalog?.Exact(row) is not {} exact)return new(Unverified:true);
            if(row.CloudIndicator || exact.Cloud)
                return new(byId.GetValueOrDefault(exact.Id)??new(exact.Id,null,exact.Status));
            return new();
        }
        var entry=catalog?.Confirmed(row.Name);
        byTitle.TryGetValue(row.Name,out var names);
        if(duplicateRow || catalog?.Issue(row.Name)==MatchIssue.Ambiguous)
            return new(Ambiguous:true);
        if(entry!=null && entry.Host==catalog?.ActiveCloudHost && (entry.Cloud || byId.ContainsKey(entry.Id))){
            // The desktop catalog can use a conversation UUID even when the CLI uses a different ID.
            // Never transfer metadata between these two IDs based on the title.
            if(names?.Any(named=>named.Id!=entry.Id)==true)return new(Ambiguous:true);
            return new(byId.GetValueOrDefault(entry.Id)??new(entry.Id,null,entry.Status));
        }
        if(names is {Count:>0}){
            if(names.Count!=1 || catalog?.KnowsTitle(row.Name)!=false)return new(Ambiguous:true);
            var task=names[0];
            if(partial)return new(Unverified:true);
            if(row.CloudIndicator || (!string.IsNullOrWhiteSpace(row.ProjectLabel) && row.ProjectLabel==task.Environment))
                return new(task);
            return new(Unverified:true);
        }
        if(uncertainTitles.Contains(row.Name))return new(Unverified:true);
        return row.CloudIndicator?new(new("",null,null)):new();
    }

    internal CloudIndex WithoutDetails()
    {
        if(byId.Count==0)return this;
        var offline=new CloudIndex();
        offline.uncertainTitles.UnionWith(byTitle.Keys);
        return offline;
    }

    internal string? AddPage(JsonElement page)
    {
        foreach(var item in page.GetProperty("tasks").EnumerateArray()){
            string? Field(string key)=>item.TryGetProperty(key,out var v) && v.ValueKind==JsonValueKind.String?v.GetString():null;
            var id=TaskId(Field("id"));
            if(id==null || Field("url") is {} url && LinkId(url)!=id)
                throw new InvalidDataException("Unexpected Codex Cloud task identity.");
            var task=new CloudTask(id,Field("environment_label")??Field("environment_id"),Field("status"));
            // A moving page boundary must not turn two snapshots into one 'unique' match.
            if(!byId.TryAdd(id,task))throw new InvalidDataException("Cloud task pages changed during lookup.");
            if(Field("title") is not {Length:>0} title)continue;
            if(!byTitle.TryGetValue(title,out var group))byTitle.Add(title,group=[]);
            group.Add(task);
        }
        var cursor=page.GetProperty("cursor");
        return cursor.ValueKind==JsonValueKind.Null?null:cursor.GetString();
    }

    internal static async Task<CloudIndex> ReadAsync(string exe,string root,CancellationToken token)
    {
        var index=new CloudIndex();
        var cursors=new HashSet<string>(StringComparer.Ordinal);
        string? cursor=null;
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        do{
            var start=new ProcessStartInfo(exe){UseShellExecute=false,CreateNoWindow=true,
                RedirectStandardOutput=true,StandardOutputEncoding=Encoding.UTF8,RedirectStandardError=true,
                RedirectStandardInput=true,WorkingDirectory=Path.GetDirectoryName(exe)!};
            start.Environment["CODEX_HOME"]=root;
            foreach(var arg in new[]{"cloud","list","--json","--limit","20"})start.ArgumentList.Add(arg);
            if(cursor!=null){start.ArgumentList.Add("--cursor");start.ArgumentList.Add(cursor);}
            deadline.Token.ThrowIfCancellationRequested();
            using var process=Process.Start(start)??throw new IOException("Codex CLI unavailable.");
            using var stop=deadline.Token.Register(()=>{
                try{if(!process.HasExited)process.Kill(entireProcessTree:true);}
                catch(Exception ex) when(ex is InvalidOperationException or System.ComponentModel.Win32Exception){ }
            });
            process.StandardInput.Close();
            var output=process.StandardOutput.ReadToEndAsync(deadline.Token);
            var errors=process.StandardError.BaseStream.CopyToAsync(Stream.Null,deadline.Token);
            await Task.WhenAll(output,errors,process.WaitForExitAsync(deadline.Token)).ConfigureAwait(false);
            if(process.ExitCode!=0)throw new IOException("Codex Cloud list unavailable.");
            using var page=JsonDocument.Parse(await output.ConfigureAwait(false));
            cursor=index.AddPage(page.RootElement);
            if(cursor!=null && (cursor.Length==0 || !cursors.Add(cursor) || cursors.Count>=50)){
                index.partial=true;
                break;
            }
        }while(cursor!=null);
        return index;
    }
}

// The visible window selects the packaged CLI. Keep task metadata in memory only.
internal sealed class CloudFeed(string root):IDisposable
{
    CancellationTokenSource? request;
    string? exe;
    nint window;
    string? desktopAccount;
    long nextRead,nextScopeCheck,expires;
    DateTime loginStamp;
    internal CloudIndex Index {get;private set;}=CloudIndex.Empty;

    internal void Tick(nint hwnd,bool hovered,string? account,long now)
    {
        if(hwnd==0)return;
        if(window!=hwnd){Reset();window=hwnd;}
        if(desktopAccount!=account){ClearRequest();desktopAccount=account;}
        if(!hovered)return;
        if(expires!=0 && now>=expires){Index=Index.WithoutDetails();expires=0;}
        if(now>=nextScopeCheck){
            nextScopeCheck=now+1000;
            // Only observe file metadata. The CLI owns authentication.
            DateTime stamp;
            try{stamp=File.GetLastWriteTimeUtc(Path.Combine(root,"auth.json"));}
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){ClearRequest();return;}
            if(stamp!=loginStamp){ClearRequest();loginStamp=stamp;}
        }
        if(now<nextRead || request!=null)return;
        exe??=Native.CloudCli(hwnd);
        if(exe==null){nextRead=now+60_000;return;}
        request=new();
        _=Refresh(exe,request);
    }

    async Task Refresh(string path,CancellationTokenSource active)
    {
        try{
            var result=await Task.Run(()=>CloudIndex.ReadAsync(path,root,active.Token));
            if(request==active){Index=result;nextRead=Environment.TickCount64+60_000;expires=nextRead+30_000;}
        }catch(Exception ex) when(ex is OperationCanceledException or IOException or InvalidDataException or JsonException or
            InvalidOperationException or KeyNotFoundException or System.ComponentModel.Win32Exception or UnauthorizedAccessException){
            if(request==active){Index=Index.WithoutDetails();nextRead=Environment.TickCount64+60_000;}
        }finally{
            if(request==active)request=null;
            active.Dispose();
        }
    }

    void ClearRequest(){
        var active=request;request=null;active?.Cancel();
        Index=CloudIndex.Empty;nextRead=0;
    }
    internal void Reset(){ClearRequest();window=0;exe=null;nextScopeCheck=0;}
    public void Dispose()=>Reset();
}
