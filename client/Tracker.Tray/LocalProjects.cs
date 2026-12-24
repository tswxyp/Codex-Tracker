using System.Text.Json;

namespace CodexTracker.Tray;

internal sealed record NativeProject(string Id,string Name,string Location);
internal sealed class LocalProjects
{
    internal Dictionary<string,NativeProject> Items {get;}=new(StringComparer.Ordinal);
    internal Dictionary<string,string> ByThread {get;}=new(StringComparer.Ordinal);
    internal Dictionary<string,string?> ByName {get;}=new(StringComparer.Ordinal);
    internal static LocalProjects Read(string root)
    {
        // New desktop versions leave an old JSON snapshot behind after migrating.
        // Fetch just the membership keys in one read, never merge two generations.
        using var db=Data.OpenDesktopSettings(root);
        if(db!=null){
            using var q=db.CreateCommand();
            q.CommandText="""
                SELECT key,value FROM settings WHERE scope='global' AND key IN
                ('local-projects','thread-project-assignments','thread-project-membership-host-ids','projectless-thread-ids')
                """;
            var fields=new Dictionary<string,JsonElement>(StringComparer.Ordinal);
            using(var reader=q.ExecuteReader())while(reader.Read())
                fields.Add(reader.GetString(0),JsonSerializer.Deserialize<JsonElement>(reader.GetString(1)));
            if(fields.Count>0)return Parse(fields.GetValueOrDefault("local-projects"),fields.GetValueOrDefault("thread-project-assignments"),
                fields.GetValueOrDefault("thread-project-membership-host-ids"),fields.GetValueOrDefault("projectless-thread-ids"));
        }
        using var file=TitleCatalog.OpenSide(Path.Combine(root,".codex-global-state.json"),true);
        if(file==null)return new();
        using var document=JsonDocument.Parse(file);
        var state=document.RootElement;
        JsonElement Field(string name)=>state.TryGetProperty(name,out var value)?value:default;
        return Parse(Field("local-projects"),Field("thread-project-assignments"),
            Field("thread-project-membership-host-ids"),Field("projectless-thread-ids"));
    }
    static LocalProjects Parse(JsonElement projects,JsonElement assignments,JsonElement hosts,JsonElement list)
    {
        var result=new LocalProjects();
        if(projects.ValueKind!=JsonValueKind.Object)return result;
        static string? Field(JsonElement item,string key)=>item.ValueKind==JsonValueKind.Object &&
            item.TryGetProperty(key,out var v) && v.ValueKind==JsonValueKind.String?v.GetString():null;
        foreach(var p in projects.EnumerateObject()){
            var name=Field(p.Value,"name");
            if(Field(p.Value,"id")!=p.Name || string.IsNullOrWhiteSpace(name))continue;
            var location=p.Value.TryGetProperty("rootPaths",out var paths) && paths.ValueKind==JsonValueKind.Array
                ?paths.EnumerateArray().FirstOrDefault().ToString():"";
            result.Items[p.Name]=new(p.Name,name,location);
            if(!result.ByName.TryAdd(name,p.Name))result.ByName[name]=null;
        }
        if(assignments.ValueKind!=JsonValueKind.Object)return result;
        var unassigned=new HashSet<string>(StringComparer.Ordinal);
        if(list.ValueKind==JsonValueKind.Array)
            foreach(var id in list.EnumerateArray())if(id.ValueKind==JsonValueKind.String)unassigned.Add(id.GetString()!);
        foreach(var a in assignments.EnumerateObject()){
            if(unassigned.Contains(a.Name) || (hosts.ValueKind==JsonValueKind.Object && hosts.TryGetProperty(a.Name,out var host)
                && (host.ValueKind!=JsonValueKind.String || host.GetString()!="local")))continue;
            if(Field(a.Value,"projectKind")=="local" && Field(a.Value,"projectId") is {} id && result.Items.ContainsKey(id))
                result.ByThread[a.Name]=id;
        }
        return result;
    }
}

internal sealed record ReceiptTotals(MoneyAmount[] ByCurrency,bool FromChats);
internal sealed record ProjectFigures(string? Project=null,ReceiptTotals? Income=null,MoneyAmount? Cost=null,
    bool HasZeroIncome=false,MoneyAmount? ZeroCost=null,bool Unavailable=false,bool AssumedStandard=false);

internal static class SidebarData
{
    internal static DisplayData Read(string root,string database,TitleCatalog catalog,string[] visible,SidebarSettings settings,
        IEnumerable<string>? projectNames=null)
    {
        LocalProjects projects;
        Dictionary<string,MoneyAmount[]> income,chatIncome;
        bool unavailable=false;
        try{
            projects=LocalProjects.Read(root);
            var receipts=settings.ReadReceipts();
            Dictionary<string,MoneyAmount[]> ByEntry(string scope)=>receipts.Where(r=>r.Scope==scope)
                .GroupBy(r=>r.Entry).ToDictionary(g=>g.Key,g=>g.Select(r=>r.Amount.MoneyValue).ToArray(),StringComparer.Ordinal);
            income=ByEntry("project");chatIncome=ByEntry("chat");
        }catch(Exception e) when(e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException){
            projects=new();income=new();chatIncome=new();unavailable=true;
        }
        var funded=new HashSet<string>(income.Keys,StringComparer.Ordinal);
        foreach(var thread in chatIncome.Keys)
            if(projects.ByThread.TryGetValue(thread,out var project))funded.Add(project);
        var wanted=visible.Select(id=>projects.ByThread.GetValueOrDefault(id)).OfType<string>().Where(funded.Contains).ToHashSet();
        var headers=(projectNames??[]).Distinct(StringComparer.Ordinal).ToArray();
        wanted.UnionWith(headers.Select(name=>projects.ByName.GetValueOrDefault(name)).OfType<string>());
        var members=projects.ByThread.Where(kv=>wanted.Contains(kv.Value)).ToLookup(kv=>kv.Value,kv=>kv.Key,StringComparer.Ordinal);
        var ids=visible.Concat(members.SelectMany(g=>g)).Distinct().ToArray();
        var speeds=settings.Speeds.Snapshot();
        var usage=Data.Read(database,root,ids.Length>500?null:ids,speeds);
        SubscriptionPlan? plan=null;
        try{plan=settings.ReadPlan();}catch(Microsoft.Data.Sqlite.SqliteException){ }
        foreach(var stats in usage.Values){
            stats.HasPlan=plan!=null;
            stats.Value=plan!=null?SubscriptionCost.Estimate(stats.Usage,plan):null;
        }
        var figures=new Dictionary<string,ProjectFigures>(StringComparer.Ordinal);
        foreach(var project in wanted){
            decimal? totalCost=members.Contains(project)?0m:null,zeroCost=0m;
            bool hasZero=false,assumed=false;
            foreach(var thread in members[project]){
                var estimate=usage.GetValueOrDefault(thread)?.Value;
                decimal? memberCost=estimate is {UnpricedTokens:0}?estimate.Cost.Amount:null;
                totalCost+=memberCost;
                assumed|=estimate is {UnpricedTokens:0,AssumedStandard:true};
                if(chatIncome.GetValueOrDefault(thread) is {} amounts && amounts.All(a=>a.Amount==0)){
                    hasZero=true;zeroCost+=memberCost;
                }
            }
            var receipt=income.TryGetValue(project,out var manual)?new ReceiptTotals(manual,false):
                funded.Contains(project)?new ReceiptTotals(members[project].Where(chatIncome.ContainsKey).SelectMany(thread=>chatIncome[thread]).ToArray(),true):null;
            MoneyAmount? InPlanCurrency(decimal? value)=>plan!=null && value.HasValue?new(value.Value,plan.Paid.Currency):null;
            figures.Add(project,new(project,receipt,InPlanCurrency(totalCost),hasZero,InPlanCurrency(zeroCost),AssumedStandard:assumed));
        }
        var rows=new Dictionary<string,Stats>(StringComparer.Ordinal);
        foreach(var thread in visible){
            if(!usage.TryGetValue(thread,out var stats))stats=new(){HasPlan=plan!=null};
            stats.ChatIncome=chatIncome.GetValueOrDefault(thread);
            if(unavailable)stats.Project=new(Unavailable:true);
            if(projects.ByThread.TryGetValue(thread,out var project))stats.Project=figures.GetValueOrDefault(project)??new(project);
            rows[thread]=stats;
        }
        var summaries=new Dictionary<string,ProjectMatch>(StringComparer.Ordinal);
        foreach(var name in headers){
            if(!projects.ByName.TryGetValue(name,out var id)){summaries.Add(name,new());continue;}
            if(id==null){summaries.Add(name,new(Ambiguous:true));continue;}
            var chats=members[id].Select(thread=>usage.GetValueOrDefault(thread)).ToArray();
            summaries.Add(name,new(Combine(name,chats,figures[id],plan)));
        }
        return new(catalog,rows,Environment.TickCount64){Projects=summaries,ProjectsUnavailable=unavailable};
    }

    static Stats Combine(string name,Stats?[] chats,ProjectFigures figures,SubscriptionPlan? plan)
    {
        // Price each original entry before combining rows for the card. A missing
        // cache count or an unsupported speed must not invalidate other usage.
        var entries=chats.OfType<Stats>().SelectMany(chat=>chat.Usage).ToArray();
        var summary=new Stats{
            HasPlan=plan!=null,Project=figures,Summary=new(name,chats.Length,chats.Count(chat=>chat?.Total!=null)),
            Value=plan==null?null:SubscriptionCost.Estimate(entries,plan)
        };
        // Keep formatting work on the UI timer proportional to distinct model settings.
        foreach(var group in entries.GroupBy(u=>(u.Model,u.Confidence,u.Speed,u.Effort))){
            var key=group.Key;
            summary.Usage.Add(new(key.Model,key.Confidence,group.Sum(u=>u.Total),group.Sum(u=>u.Input),group.Sum(u=>u.Output),
                group.All(u=>u.Read.HasValue)?group.Sum(u=>u.Read):null,
                group.All(u=>u.Write.HasValue)?group.Sum(u=>u.Write):null,key.Speed,
                group.All(u=>u.Reasoning.HasValue)?group.Sum(u=>u.Reasoning):null,key.Effort));
        }
        return summary;
    }
}
