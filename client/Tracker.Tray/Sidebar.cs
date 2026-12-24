using Interop.UIAutomationClient;
using static Interop.UIAutomationClient.UIA_PropertyIds;
using static Interop.UIAutomationClient.UIA_ControlTypeIds;
using static Interop.UIAutomationClient.TreeScope;

namespace CodexTracker.Tray;

internal enum SidebarKind { Chat, Project, AmbiguousProject }
internal sealed record ChatRow(string Name, Rectangle Bounds, Rectangle[] Actions, bool Current, int? TimeLeft=null, bool HitVerified=true,
    string? TaskId=null, string? ProjectLabel=null, bool CloudIndicator=false,ChatIdentity? SelectedIdentity=null,SidebarKind Kind=SidebarKind.Chat)
{
    internal bool IsProject=>Kind!=SidebarKind.Chat;
    internal RowAnchor Anchor=>new(Name,Bounds,Current,TaskId,ProjectLabel,CloudIndicator,Kind);
    internal bool SameAnchor(ChatRow other)=>Anchor==other.Anchor && SelectedIdentity==other.SelectedIdentity;
}
internal readonly record struct RowAnchor(string Name,Rectangle Bounds,bool Current,string? TaskId,string? ProjectLabel,bool Cloud,SidebarKind Kind);
internal sealed record SidebarFrame(nint Window,Rectangle WindowBounds,int Dpi,List<ChatRow> Rows,int Candidates,int ScrollAncestors,long Started);

internal sealed class Sidebar
{
    readonly Dictionary<RowAnchor,long> verified=new();
    RowAnchor[] lastLayout=[];
    internal void Invalidate(){verified.Clear();lastLayout=[];}
    nint panelWindow;
    List<IUIAutomationElement> livePanels=[];
    int scrollAbove;
    readonly IUIAutomation ui=new CUIAutomation8();
    readonly IUIAutomationCacheRequest cache;
    readonly IUIAutomationCondition navigation,shell;
    readonly IUIAutomationTreeWalker walk;
    readonly string? codexRoot;
    SelectedChat selection=new();
    long focusScope;
    internal Sidebar(bool semanticNavigationOnly=false,string? codexRoot=null)
    {
        this.codexRoot=codexRoot;
        var limits=(IUIAutomation2)ui;
        limits.ConnectionTimeout=800;
        limits.TransactionTimeout=800;
        walk=ui.ControlViewWalker;
        cache=ui.CreateCacheRequest();
        cache.TreeFilter=ui.ControlViewCondition;
        cache.TreeScope=TreeScope_Subtree;
        foreach(int id in new[]{UIA_ControlTypePropertyId,UIA_NamePropertyId,UIA_ClassNamePropertyId,UIA_BoundingRectanglePropertyId,
            UIA_IsOffscreenPropertyId,UIA_AriaPropertiesPropertyId,UIA_IsScrollPatternAvailablePropertyId,UIA_IsInvokePatternAvailablePropertyId,
            UIA_AutomationIdPropertyId,UIA_ValueValuePropertyId,UIA_LegacyIAccessibleValuePropertyId,UIA_HelpTextPropertyId})
            cache.AddProperty(id);
        shell=semanticNavigationOnly?ui.CreateFalseCondition():ui.CreatePropertyConditionEx(UIA_ClassNamePropertyId,"app-shell-left-panel",PropertyConditionFlags.PropertyConditionFlags_MatchSubstring);
        navigation=ui.CreatePropertyCondition(UIA_AriaRolePropertyId,"navigation");
    }
    static Rectangle Box(IUIAutomationElement e)
    {
        var b=e.CachedBoundingRectangle;
        return Rectangle.FromLTRB(b.left,b.top,b.right,b.bottom);
    }
    bool HitsRow(IUIAutomationElement row,Point point)
    {
        var p=new tagPOINT{x=point.X,y=point.Y};
        for(int attempt=0;attempt<2;attempt++)
        {
            var hit=ui.ElementFromPoint(p);
            for(int i=0;hit!=null && i<8;i++,hit=walk.GetParentElement(hit))
                if(ui.CompareElements(row,hit)!=0)return true;
            if(attempt==0)Thread.Sleep(16);
        }
        return false;
    }
    internal SidebarFrame Read(nint window,bool probePoints=true,bool prioritizeHover=false,ChatRow? anchor=null,long focusVersion=0)
    {
        long started=Environment.TickCount64;
        var outer=Native.Bounds(window);
        int dpi=(int)Native.GetDpiForWindow(window),candidates=0,scroll=0;
        if(panelWindow!=window || livePanels.Count==0)
        {
            var root=ui.ElementFromHandle(window);
            var found=root.FindAll(TreeScope_Descendants,shell);
            if(found.Length==0)found=root.FindAll(TreeScope_Descendants,navigation);
            livePanels=[];scrollAbove=0;panelWindow=window;
            for(int i=0;i<found.Length;i++)
            {
                var panel=found.GetElement(i);livePanels.Add(panel);
                for(var p=walk.GetParentElement(panel);p!=null;p=walk.GetParentElement(p))
                {
                    if(Convert.ToBoolean(p.GetCurrentPropertyValue(UIA_IsScrollPatternAvailablePropertyId))){scrollAbove++;break;}
                    if(p.CurrentControlType==UIA_WindowControlTypeId)break;
                }
            }
        }
        var ordered=new List<(IUIAutomationElement Element,ChatRow Row,Point Probe)>();
        var panels=new List<IUIAutomationElement>();
        scroll=scrollAbove;
        try
        {
            foreach(var live in livePanels)
            {
                var panel=live.BuildUpdatedCache(cache);
                if(panel.CachedIsOffscreen==0 && Box(panel).IntersectsWith(outer)){
                    panels.Add(panel);
                    Visit(panel,outer,0,0,0);
                }
            }
        }
        catch{livePanels.Clear();throw;}
        if(ordered.Count==0)livePanels.Clear();
        void Visit(IUIAutomationElement node,Rectangle clip,int parent,int grand,int great,string? projectLabel=null)
        {
            var b=Box(node);
            int type=node.CachedControlType;
            if(b.Width>0 && b.Height>0)clip=Rectangle.Intersect(b,clip);
            if(clip.Width<=0 || clip.Height<=0)return;
            if(Convert.ToBoolean(node.GetCachedPropertyValue(UIA_IsScrollPatternAvailablePropertyId)))scroll++;
            var children=node.GetCachedChildren();
            bool inListItem=parent==UIA_GroupControlTypeId && grand==UIA_ListItemControlTypeId && great==UIA_ListControlTypeId;
            if(type==UIA_GroupControlTypeId && HasClass(node,"group/cwd"))projectLabel=node.CachedName;
            bool directLink=type==UIA_HyperlinkControlTypeId && inListItem && TaskId(node)!=null;
            // The folder toggle is a sibling of the nested chat list. The enclosing
            // list item can span hundreds of pixels, even when only one row is visible.
            bool folder=IsFolderButton(node);
            bool legacyRow=folder || directLink || type==UIA_ButtonControlTypeId && inListItem &&
                Convert.ToBoolean(node.GetCachedPropertyValue(UIA_IsInvokePatternAvailablePropertyId));
            int titleIndex=-1;
            string? title=legacyRow?node.CachedName:null;
            if(type==UIA_GroupControlTypeId && (inListItem || (parent==UIA_ListItemControlTypeId && grand==UIA_ListControlTypeId)) &&
                HasClass(node,"sidebar-item") && children!=null)
            {
                // Codex 26.1117 exposes the row bounds and aria-current on a group.
                // Its primary title button is distinct from the adjacent menu and pin controls.
                for(int i=0;i<children.Length;i++){
                    var child=children.GetElement(i);
                    if(child.CachedControlType!=UIA_ButtonControlTypeId && child.CachedControlType!=UIA_HyperlinkControlTypeId)continue;
                    bool titleButton=HasClass(child,"before:sidebar-item") ||
                        (child.CachedName==node.CachedName && (child.CachedAriaProperties??"").Split(';').Contains("hasinterestfor=true")) ||
                        (child.CachedControlType==UIA_HyperlinkControlTypeId && TaskId(child)!=null);
                    if(!titleButton)continue;
                    if(titleIndex>=0)return;
                    titleIndex=i;title=child.CachedName;
                }
                if(titleIndex<0 && (node.CachedClassName??"").Contains("app-action-sidebar-thread-selected",StringComparison.Ordinal))return;
            }
            if(legacyRow || titleIndex>=0)
            {
                candidates++;
                if(node.CachedIsOffscreen!=0 || b.Width<1 || b.Height<1 || string.IsNullOrWhiteSpace(title))return;
                var actions=new List<Rectangle>();
                int? timeLeft=null;
                bool cloud=CloudHint(node);
                void ActionBounds(IUIAutomationElementArray? array,int primaryButton=-1)
                {
                    if(array==null)return;
                    for(int j=0;j<array.Length;j++)
                    {
                        var child=array.GetElement(j);
                        var bounds=Box(child);
                        if(child.CachedIsOffscreen!=0)continue;
                        if(child.CachedAutomationId=="cloud-thread-environment-icon")cloud=true;
                        if(j!=primaryButton && child.CachedControlType==UIA_ButtonControlTypeId && bounds.IntersectsWith(b)){
                            actions.Add(bounds);
                            continue;
                        }
                        // Some Codex versions expose the timestamp as a separate text run.
                        if(child.CachedControlType==UIA_TextControlTypeId && bounds.Width>0 &&
                            bounds.Left>b.Left+b.Width/2 && b.Contains(bounds) &&
                            child.CachedName!=title && IsTimestamp(child.CachedName))
                            timeLeft=Math.Min(timeLeft??bounds.Left,bounds.Left);
                        ActionBounds(child.GetCachedChildren());
                    }
                }
                ActionBounds(children,titleIndex);
                var primary=titleIndex<0?node:children!.GetElement(titleIndex);
                bool current=!folder && ((node.CachedAriaProperties??"").Split(';').Contains("current=page") ||
                    (titleIndex>=0 && (primary.CachedAriaProperties??"").Split(';').Contains("current=page")));
                var probe=new Point(clip.Left+Math.Min(clip.Width/2,OverlayLayout.Px(18,dpi)),clip.Top+clip.Height/2);
                if(titleIndex>=0){
                    // The indentation of a project chat can hit the document instead of the row.
                    var label=Rectangle.Intersect(clip,Box(children!.GetElement(titleIndex)));
                    if(label.Width>0 && label.Height>0)probe=new(label.Left+label.Width/2,label.Top+label.Height/2);
                }
                string? taskId=TaskId(primary)??TaskId(node);
                cloud|=titleIndex>=0 && CloudHint(primary);
                ordered.Add((node,new(title,clip,actions.ToArray(),current,timeLeft,TaskId:taskId,ProjectLabel:projectLabel,CloudIndicator:cloud,
                    Kind:folder?SidebarKind.Project:SidebarKind.Chat),probe));
                return;
            }
            if(children==null)return;
            for(int j=0;j<children.Length;j++)Visit(children.GetElement(j),clip,type,parent,grand,projectLabel);
        }
        var rows=new List<ChatRow>();
        if(ordered.Any(item=>item.Row.IsProject)){
            // An account folder and a local project can have the same name.
            // Check offscreen siblings in this cached tree too, without another live query.
            var seen=new HashSet<string>(StringComparer.Ordinal);
            var ambiguous=new HashSet<string>(StringComparer.Ordinal);
            void CountFolders(IUIAutomationElement element){
                if(element.CachedControlType==UIA_ButtonControlTypeId){
                    if(IsFolderButton(element) && element.CachedName is {} name && !seen.Add(name))ambiguous.Add(name);
                    return;
                }
                if(element.GetCachedChildren() is not {} group)return;
                for(int i=0;i<group.Length;i++)CountFolders(group.GetElement(i));
            }
            foreach(var panel in panels)CountFolders(panel);
            for(int i=0;i<ordered.Count;i++){
                var item=ordered[i];
                if(item.Row.IsProject && ambiguous.Contains(item.Row.Name))
                    ordered[i]=(item.Element,item.Row with{Kind=SidebarKind.AmbiguousProject},item.Probe);
            }
        }
        if(codexRoot!=null){
            if(focusVersion!=focusScope){selection=new();focusScope=focusVersion;}
            var selected=ordered.Where(item=>item.Row.Current).Take(2).ToArray();
            var item=selected.Length==1?selected[0]:default;
            var runtime=item.Element?.GetRuntimeId();
            string? key=runtime is {Length:>0}?string.Join(".",runtime)+"/"+item.Row.Name:null;
            var route=Native.SingleForegroundWindow(window)?DesktopRoute.Read(codexRoot):null;
            if(Native.GetForegroundWindow()!=window)route=null;
            var identity=selection.Observe(window,key,route,Environment.TickCount64);
            if(identity!=null && item.Row!=null){
                int i=ordered.IndexOf(item);
                ordered[i]=(item.Element!,item.Row with{SelectedIdentity=identity},item.Probe);
            }
        }
        // Keep all structural candidates for duplicate-title checks. The interactive path
        // only needs a fresh hit on the hovered row or the row owning the open card.
        var mouse=Cursor.Position;
        var keys=ordered.Select(item=>item.Row.Anchor).ToArray();
        if(!lastLayout.SequenceEqual(keys))verified.Clear();
        lastLayout=keys;
        foreach(var (element,row,primaryPoint) in ordered)
        {
            var b=row.Bounds;
            var p=primaryPoint;
            var key=row.Anchor;
            if(!probePoints){rows.Add(row);continue;}
            bool onRow=b.Contains(mouse);
            bool previousAnchor=anchor!=null && anchor.SameAnchor(row);
            bool valid=verified.TryGetValue(key,out long until) && until>started;
            if(prioritizeHover && !onRow && !previousAnchor && !row.Current && !valid){
                rows.Add(row with {HitVerified=false});
                continue;
            }
            if(Native.GetAncestor(Native.WindowFromPoint(p),2)!=window){
                if(onRow && Native.GetAncestor(Native.WindowFromPoint(mouse),2)==window)p=mouse;
                else{
                    verified.Remove(key);
                    if(prioritizeHover)rows.Add(row with {HitVerified=false});
                    continue;
                }
            }
            if(!valid || onRow)
            {
                var probe=onRow && Native.GetAncestor(Native.WindowFromPoint(mouse),2)==window?mouse:p;
                bool hit=HitsRow(element,probe);
                if(!hit && probe!=p)hit=HitsRow(element,p);
                if(!hit){
                    verified.Remove(key);
                    if(prioritizeHover)rows.Add(row with {HitVerified=false});
                    continue;
                }
                verified[key]=started+2500+Random.Shared.Next(2000);
            }
            rows.Add(row);
        }
        return new(window,outer,dpi,rows,candidates,scroll,started);
    }
    static bool HasClass(IUIAutomationElement element,string token)=>
        (element.CachedClassName??"").Split(' ',StringSplitOptions.RemoveEmptyEntries).Contains(token,StringComparer.Ordinal);
    static bool IsFolderButton(IUIAutomationElement element){
        if(element.CachedControlType!=UIA_ButtonControlTypeId || element.CachedClassName is not {} classes ||
            !classes.Contains("group/",StringComparison.Ordinal))return false;
        return classes.Split(' ',StringSplitOptions.RemoveEmptyEntries).Any(token=>token is "group/folder-row" or "group/cwd");
    }
    static string? TaskId(IUIAutomationElement element)=>CloudIndex.TaskId(element.CachedAutomationId) ??
        (element.CachedControlType==UIA_HyperlinkControlTypeId
            ?CloudIndex.LinkId(element.GetCachedPropertyValue(UIA_ValueValuePropertyId) as string) ??
                CloudIndex.LinkId(element.GetCachedPropertyValue(UIA_LegacyIAccessibleValuePropertyId) as string):null);
    static bool CloudHint(IUIAutomationElement element)=>element.CachedAutomationId=="cloud-thread-environment-icon" ||
        element.CachedHelpText is "This conversation is running in Codex Cloud." or "此对话正在 Codex 云端运行。";
    static bool IsTimestamp(string? text)=>text is {Length:>0 and <=24} &&
        System.Text.RegularExpressions.Regex.IsMatch(text.Trim(),
            @"^(?:刚刚|昨天|今天|now|today|yesterday|\d{1,2}:\d{2}|\d+\s*(?:[smhdwy]|秒|分钟|小时|天|周|个月|年)(?:前| ago)?)$",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant|System.Text.RegularExpressions.RegexOptions.IgnoreCase);
}
