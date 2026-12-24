namespace CodexTracker.Tray;

internal enum CardAction {Chat,Project,Report,Subscription}
internal sealed record IncomeButtons(string? Chat,string? Project,string Report,string? Subscription)
{
    internal (Rectangle Chat,Rectangle Project,Rectangle Report,Rectangle Subscription) Layout(Rectangle area,int dpi)
    {
        int gap=OverlayLayout.Px(8,dpi),height=OverlayLayout.Px(32,dpi),width=(area.Width-gap)/2;
        var full=new Rectangle(area.Left,area.Top,area.Width,height);
        var first=Chat==null?Rectangle.Empty:Project==null?full:new Rectangle(area.Left,area.Top,width,height);
        var second=Project==null?Rectangle.Empty:Chat==null?full:new Rectangle(area.Left+width+gap,area.Top,area.Width-width-gap,height);
        int footer=area.Top+height+OverlayLayout.Px(15,dpi);
        var report=new Rectangle(area.Right-(area.Width-width-gap),footer,area.Width-width-gap,area.Bottom-footer);
        var fee=Subscription==null?Rectangle.Empty:new Rectangle(area.Left,footer,width,area.Bottom-footer);
        return (first,second,report,fee);
    }
}

// The card draws the buttons. This owned window only captures clicks inside their bounds.
internal sealed class IncomeActionBar:Form
{
    internal event Action<CardAction>? EditRequested;
    internal event Action? DismissRequested;
    sealed class ActionButton:Button
    {
        internal ActionButton(){
            SetStyle(ControlStyles.Selectable,false);
            TabStop=false;Cursor=Cursors.Hand;UseMnemonic=false;
        }
    }
    readonly ActionButton dismiss=new(),chat=new(),project=new(),report=new(),subscription=new();
    (CardTargets Targets,int Dpi,IncomeButtons? Buttons,string CloseLabel) layout;

    internal IncomeActionBar(){
        FormBorderStyle=FormBorderStyle.None;AutoScaleMode=AutoScaleMode.None;
        ShowInTaskbar=false;StartPosition=FormStartPosition.Manual;
        // Windows routes clicks through a layered window at alpha zero. One is hit-testable.
        Opacity=1d/255;
        Controls.AddRange([dismiss,chat,project,report,subscription]);
        dismiss.Click+=(_,_)=>DismissRequested?.Invoke();
        chat.Click+=(_,_)=>EditRequested?.Invoke(CardAction.Chat);
        project.Click+=(_,_)=>EditRequested?.Invoke(CardAction.Project);
        report.Click+=(_,_)=>EditRequested?.Invoke(CardAction.Report);
        subscription.Click+=(_,_)=>EditRequested?.Invoke(CardAction.Subscription);
    }
    protected override CreateParams CreateParams{get{var p=base.CreateParams;p.ExStyle|=0x08000000|0x80;return p;}}
    protected override bool ShowWithoutActivation=>true;
    protected override void WndProc(ref Message m){
        if(m.Msg==0x21){m.Result=3;return;} // MA_NOACTIVATE
        base.WndProc(ref m);
    }

    internal void Place(Overlay owner,nint codexWindow,CardTargets targets,IncomeButtons? buttons,string closeLabel)
    {
        if(targets==default){Hide();return;}
        if(Bounds!=owner.CardBounds)Bounds=owner.CardBounds;
        if(layout!=(targets,owner.CardDpi,buttons,closeLabel)){
            var shape=new Region();
            shape.MakeEmpty();
            void Bind(ActionButton button,Rectangle area,string? text){
                button.Visible=!area.IsEmpty && text!=null;
                if(area.IsEmpty || text==null)return;
                button.Bounds=area;
                button.Text=text;
                shape.Union(area);
            }
            Bind(dismiss,targets.Close,closeLabel);
            var areas=buttons!=null && !targets.Footer.IsEmpty?buttons.Layout(targets.Footer,owner.CardDpi):default;
            Bind(chat,areas.Chat,buttons?.Chat);
            Bind(project,areas.Project,buttons?.Project);
            Bind(report,areas.Report,buttons?.Report);
            Bind(subscription,areas.Subscription,buttons?.Subscription);
            var previous=Region;Region=shape;previous?.Dispose();
            layout=(targets,owner.CardDpi,buttons,closeLabel);
        }
        if(!Visible)Show(owner);
        Native.KeepAbove(Handle,owner.Handle,codexWindow);
    }
}
