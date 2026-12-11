using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CodexTracker.Tray;

internal sealed record ChatIdentity(string Host,string Id);
internal sealed record DesktopRoute(string Owner,ChatIdentity? Chat)
{
    internal const string CloudTaskHost="codex-cloud-task";
    internal static ChatIdentity? Parse(string? route,string? accountHost=null)
    {
        if(route?.StartsWith("/c/",StringComparison.Ordinal)==true || route?.StartsWith("/remote/",StringComparison.Ordinal)==true){
            string thread=route[(route.LastIndexOf('/')+1)..];
            if(route!="/c/"+thread && route!="/remote/"+thread)return null;
            if(CloudIndex.TaskId(thread)!=null)return new(CloudTaskHost,thread);
            return route.StartsWith("/c/",StringComparison.Ordinal) && accountHost!=null && Guid.TryParseExact(thread,"D",out var conversation)
                ?new(accountHost,conversation.ToString("D")):null;
        }
        if(route==null || !route.StartsWith("/local/",StringComparison.Ordinal))return null;
        string[] parts=route[7..].Split('?',2);
        if(!Guid.TryParseExact(parts[0],"D",out var id))return null;
        string host="local";
        if(parts.Length==2){
            const string prefix="hostId=";
            if(!parts[1].StartsWith(prefix,StringComparison.Ordinal) || parts[1].Contains('&'))return null;
            host=Uri.UnescapeDataString(parts[1][prefix.Length..]);
            if(string.IsNullOrWhiteSpace(host) || host.Length>256 || host.Any(char.IsControl) ||
                host==CloudTaskHost || host.StartsWith("chatgpt:",StringComparison.Ordinal))return null;
        }
        return new(host,id.ToString("D"));
    }

    internal static DesktopRoute? Read(string root)
    {
        string path=Path.Combine(root,".codex-global-state.sqlite");
        try{
            using var file=TitleCatalog.OpenSide(path,true);
            if(file==null)return null;
            // The desktop settings database currently uses rollback journaling.
            // Decline WAL format rather than opening or creating its shared-memory sidecar.
            Span<byte> header=stackalloc byte[20];
            file.ReadExactly(header);
            if(header[18]!=1 || header[19]!=1)return null;
            using var db=Data.Open(path,SqliteOpenMode.ReadOnly);
            using var read=db.BeginTransaction(deferred:true);
            using var query=db.CreateCommand();
            query.Transaction=read;
            query.CommandText="""
                SELECT scope,value FROM settings
                WHERE scope GLOB 'electron-owner-atoms:*' AND key='desktop-last-route-v1' LIMIT 2
                """;
            string owner,value;
            using(var rows=query.ExecuteReader()){
                if(!rows.Read())return null;
                owner=rows.GetString(0);value=rows.GetString(1);
                if(rows.Read() || value.Length>8192)return null;
            }
            using var json=JsonDocument.Parse(value);
            var item=json.RootElement;
            if(item.ValueKind==JsonValueKind.Object && item.TryGetProperty("route",out var property))item=property;
            if(item.ValueKind!=JsonValueKind.String)return null;
            var route=item.GetString();
            string? accountHost=null;
            if(route?.StartsWith("/c/",StringComparison.Ordinal)==true){
                query.CommandText="""
                    SELECT json_extract(value,'$.accountId'),json_extract(value,'$.userId') FROM settings
                    WHERE scope='global' AND key='environment-catalog-cache-v1'
                    """;
                using var account=query.ExecuteReader();
                if(account.Read() && account.GetValue(0) is string acc && account.GetValue(1) is string user &&
                    acc.Length>0 && user.Length>0)accountHost=$"chatgpt:{acc}:{user}";
            }
            return new(owner,Parse(route,accountHost));
        }catch(Exception e) when(e is IOException or UnauthorizedAccessException or SqliteException or JsonException or InvalidOperationException){
            return null;
        }
    }
}

// A saved route can outlive the window or lag behind its highlight. Only pair changes
// witnessed in the same foreground window. An unchanged saved value is never proof on startup.
internal sealed class SelectedChat
{
    long lastSeen,rowChanged,routeChanged;
    nint window;
    DesktopRoute? route;
    string? row;
    ChatIdentity? confirmed;

    internal ChatIdentity? Observe(nint hwnd,string? selected,DesktopRoute? next,long now)
    {
        if(window!=hwnd || now-lastSeen>2000 || next==null || next.Owner!=route?.Owner){
            window=hwnd;row=selected;route=next;rowChanged=routeChanged=0;confirmed=null;
        }else if((row!=selected && rowChanged>0 && now-rowChanged<1500 && row!=null && selected!=null) ||
            (route!=next && routeChanged>0 && now-routeChanged<1500 && route?.Chat!=null && next.Chat!=null)){
            // Multiple outstanding navigation changes cannot be paired with individual rows.
            row=selected;route=next;rowChanged=routeChanged=0;confirmed=null;
        }else{
            if(row!=selected){row=selected;rowChanged=now;confirmed=null;}
            if(route!=next){route=next;routeChanged=now;confirmed=null;}
            if(selected!=null && next.Chat!=null && rowChanged>0 && routeChanged>0 &&
                Math.Abs(rowChanged-routeChanged)<=1500 && now-Math.Max(rowChanged,routeChanged)>=300){
                confirmed=next.Chat;rowChanged=routeChanged=0;
            }
        }
        lastSeen=now;
        return confirmed;
    }
}
