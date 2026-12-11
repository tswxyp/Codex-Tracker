using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CodexTracker.Tray;

internal sealed record CatalogEntry(string Host,string Id,string Title,bool Eligible,bool Cloud=false,string? Status=null);
internal enum MatchIssue { NotIndexed, OtherDevice, Ambiguous, PendingTitle }
internal sealed class TitleCatalog
{
    readonly Dictionary<string,string> unique=new(StringComparer.Ordinal);
    readonly Dictionary<string,MatchIssue> issues=new(StringComparer.Ordinal);
    readonly Dictionary<string,CatalogEntry> confirmed=new(StringComparer.Ordinal);
    readonly HashSet<string> knownTitles;
    readonly ILookup<ChatIdentity,CatalogEntry> byIdentity;
    internal string? ActiveCloudHost {get;}
    internal TitleCatalog(IEnumerable<CatalogEntry> rows,IEnumerable<(string Title,string Id)> index,string? activeCloudHost=null)
    {
        ActiveCloudHost=activeCloudHost;
        var aliases=index.ToLookup(x=>x.Title,x=>x.Id,StringComparer.Ordinal);
        knownTitles=aliases.Select(group=>group.Key).ToHashSet(StringComparer.Ordinal);
        var records=rows.ToArray();
        byIdentity=records.ToLookup(r=>new ChatIdentity(r.Host,r.Id));
        foreach(var group in records.GroupBy(r=>r.Title,StringComparer.Ordinal))
        {
            knownTitles.Add(group.Key);
            var entries=group.ToArray();
            if(entries.Length!=1){issues[group.Key]=MatchIssue.Ambiguous;continue;}
            var r=entries[0];
            if(r.Eligible && !aliases[r.Title].Any(id=>id!=r.Id))confirmed.Add(r.Title,r);
            if(aliases[r.Title].Any(id=>id!=r.Id))issues[r.Title]=MatchIssue.Ambiguous;
            else if(r.Host!="local")issues[r.Title]=MatchIssue.OtherDevice;
            else if(!r.Eligible)issues[r.Title]=MatchIssue.PendingTitle;
            else unique.Add(r.Title,r.Id);
        }
    }
    internal string? Resolve(string title)=>unique.GetValueOrDefault(title);
    internal CatalogEntry? Exact(ChatRow row)
    {
        if(!row.Current || row.TaskId!=null || row.SelectedIdentity is not {} identity)return null;
        var matches=byIdentity[identity];
        if(matches.Count()!=1)return null;
        var match=matches.First();
        return match.Eligible && match.Title==row.Name?match:null;
    }
    internal string? LocalId(ChatRow row,bool duplicate)
    {
        if(row.TaskId!=null || row.CloudIndicator)return null;
        if(row.SelectedIdentity!=null)return Exact(row) is {Host:"local"} entry?entry.Id:null;
        return duplicate?null:Resolve(row.Name);
    }
    internal CatalogEntry? Confirmed(string title)=>confirmed.GetValueOrDefault(title);
    internal bool KnowsTitle(string title)=>knownTitles.Contains(title);
    internal MatchIssue Issue(string title)=>issues.GetValueOrDefault(title,MatchIssue.NotIndexed);

    // Never attach SQLite to the live Codex database. A private WAL index may be built only on our copy.
    internal static TitleCatalog Read(string root,string? activeCloudHost=null)
    {
        string src=Path.Combine(root,"sqlite","codex.db");
        var copy=Directory.CreateTempSubdirectory("CodexTracker-catalog-");
        try
        {
            string target=Path.Combine(copy.FullName,"catalog.db");
            CopyVerified(src,target);
            using var db=Data.Open(target,SqliteOpenMode.ReadWrite);
            using var query=db.CreateCommand();
            query.CommandText="SELECT name FROM pragma_table_info('local_thread_catalog')";
            var columns=new HashSet<string>();
            using(var schema=query.ExecuteReader()){while(schema.Read())columns.Add(schema.GetString(0));}
            string origin=columns.Contains("conversation_origin")?"conversation_origin":"NULL";
            string status=columns.Contains("chatgpt_async_status")?"chatgpt_async_status":"NULL";
            query.CommandText=$"SELECT host_id,thread_id,display_title,missing_candidate,pending_observed_title,{origin},{status} FROM local_thread_catalog";
            var rows=new List<CatalogEntry>();
            using var reader=query.ExecuteReader();
            while(reader.Read())
            {
                string host=reader.GetString(0);
                bool cloud=host.StartsWith("chatgpt:",StringComparison.Ordinal) && !reader.IsDBNull(5) && reader.GetString(5)=="tpp";
                rows.Add(new(host,reader.GetString(1),reader.GetString(2),reader.GetInt64(3)==0 && reader.GetInt64(4)==0,
                    cloud,cloud && !reader.IsDBNull(6)?reader.GetString(6):null));
            }
            var aliases=new List<(string,string)>();
            using var index=OpenSide(Path.Combine(root,"session_index.jsonl"),true);
            if(index!=null)
            {
                using var lines=new StreamReader(index);
                while(lines.ReadLine() is {} line)
                {
                    using var json=JsonDocument.Parse(line);
                    var item=json.RootElement;
                    if(item.GetProperty("thread_name").GetString() is {} title && item.GetProperty("id").GetString() is {} id)
                        aliases.Add((title,id));
                }
            }
            return new(rows,aliases,activeCloudHost);
        }
        finally
        {
            // Only delete files created in this call, including SQLite's private sidecars.
            foreach(var file in copy.GetFiles())file.Delete();
            copy.Delete();
        }
    }

    internal static void CopyVerified(string src,string target)
    {
        var sums=new Dictionary<string,byte[]?>();
        foreach(var suffix in new[]{"","-wal"})
        {
            using var input=OpenSide(src+suffix,suffix.Length!=0);
            if(input==null){sums[suffix]=null;continue;}
            if(input.Length>128L*1024*1024)throw new InvalidDataException("数据库文件超出可复核范围。");
            using var output=File.Create(target+suffix);
            using var sha=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer=new byte[65536];
            for(int n;(n=input.Read(buffer))>0;)
            {
                output.Write(buffer,0,n);
                sha.AppendData(buffer,0,n);
                if(output.Length>128L*1024*1024)throw new IOException("数据库文件正在增长。");
            }
            sums[suffix]=sha.GetHashAndReset();
        }
        foreach(var (suffix,sum) in sums)
        {
            using var input=OpenSide(src+suffix,suffix.Length!=0);
            if(input==null && sum==null)continue;
            if(input==null || sum==null || !SHA256.HashData(input).AsSpan().SequenceEqual(sum))
                throw new IOException("数据库文件更新中。");
        }
    }
    internal static FileStream? OpenSide(string path,bool optional)
    {
        try{return new(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);}
        catch(FileNotFoundException) when(optional){return null;}
    }
}


internal sealed class CatalogCache
{
    string? signature;
    TitleCatalog? previous;
    DateTime stateStamp;
    string? activeCloudHost;
    string? ReadCloudHost(string root)
    {
        try{
            string path=Path.Combine(root,".codex-global-state.json");
            var stamp=File.GetLastWriteTimeUtc(path);
            if(stamp==stateStamp)return activeCloudHost;
            using var file=TitleCatalog.OpenSide(path,true);
            string? host=null;
            if(file is {Length:>0 and <=32*1024*1024}){
                using var json=JsonDocument.Parse(file);
                if(json.RootElement.TryGetProperty("environment-catalog-cache-v1",out var cache) && cache.ValueKind==JsonValueKind.Object &&
                    cache.TryGetProperty("accountId",out var account) && account.ValueKind==JsonValueKind.String &&
                    cache.TryGetProperty("userId",out var user) && user.ValueKind==JsonValueKind.String)
                    host=$"chatgpt:{account.GetString()}:{user.GetString()}";
            }
            activeCloudHost=host;stateStamp=stamp;return host;
        }catch(Exception e) when(e is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException){return null;}
    }
    internal TitleCatalog Read(string root)
    {
        string Fingerprint()
        {
            var hashes=new List<string>();
            foreach(var (name,optional) in new[]{(Path.Combine(root,"sqlite","codex.db"),false),(Path.Combine(root,"sqlite","codex.db-wal"),true),(Path.Combine(root,"session_index.jsonl"),true)})
            {
                using var file=TitleCatalog.OpenSide(name,optional);
                if(file?.Length>128L*1024*1024)throw new InvalidDataException("目录过大。");
                hashes.Add(file==null?"-":Convert.ToHexString(SHA256.HashData(file)));
            }
            return string.Join("/",hashes);
        }
        for(int attempt=0;;attempt++)
        {
            try
            {
                string stamp=Fingerprint();
                var host=ReadCloudHost(root);
                if(signature==stamp && previous!=null && previous.ActiveCloudHost==host)return previous;
                var fresh=TitleCatalog.Read(root,host);
                if(Fingerprint()!=stamp)throw new IOException("目录更新中。");
                signature=stamp;previous=fresh;return fresh;
            }
            catch(IOException) when(attempt<2){Thread.Sleep(75);}
        }
    }
}
