using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Display;

public sealed record DisplaySessionInfo(DisplayInfo[] Displays,string[] Allowed,string Selected,long Generation,bool Unavailable=false)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public HostResolutionMenu? Resolution { get; init; }
}
public static class DisplayProtocol
{
    public const int Version=1;
    public const int TopologyVersion=2;
    public static bool Supported(int version)=>version is 0 or Version or TopologyVersion;
    public static bool Empty(Packet p)=>p.DisplayVersion==0&&p.DisplayState is null&&p.DisplayId is null&&p.DisplayGeneration==0;
    public static DisplaySessionInfo Validate(DisplaySessionInfo state,bool allowUnavailable=false)
    {
        if(state is null||state.Displays is null||state.Allowed is null||state.Selected is null)throw new InvalidDataException("Missing display state");
        DisplayTopology.Validate(state.Displays,allowUnavailable&&state.Unavailable);
        if(state.Unavailable&&(!allowUnavailable||state.Selected.Length!=0)||state.Generation is <1 or >1_000_000||state.Allowed.Length>33||!state.Unavailable&&(state.Allowed.Length==0||!state.Allowed.Contains(state.Selected,StringComparer.Ordinal))||state.Allowed.Any(id=>id is null||id!="all"&&!state.Displays.Any(d=>d.Id==id))||state.Allowed.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=state.Allowed.Length)throw new InvalidDataException("Invalid display selection grant");
        foreach(string id in state.Allowed)_=DisplayTopology.Select(state.Displays,id);
        return state with{Displays=state.Displays.ToArray(),Allowed=state.Allowed.ToArray(),Resolution=state.Resolution?.Validate(state)};
    }
    public static bool ValidCommand(Packet p)=>p.Sequence>0&&p.DisplayGeneration is >=1 and <=1_000_000&&(p.Kind switch
    {
        "display-select-v2"=>p.DisplayId is{Length:>0 and <=32}&&p==new Packet(p.Kind,p.Sequence,DisplayId:p.DisplayId,DisplayGeneration:p.DisplayGeneration),
        "display-ready-v2"=>p==new Packet(p.Kind,p.Sequence,DisplayGeneration:p.DisplayGeneration),
        "display-configured-v2"=>p==new Packet(p.Kind,p.Sequence,DisplayGeneration:p.DisplayGeneration),
        _=>false
    });
}

// Shared generation/authorization state. No OS calls or IO occur except the
// explicitly supplied bounded input/release actions under the same lock.
public sealed class DisplaySwitchSession
{
    private readonly object _sync=new();
    private DisplaySessionInfo _state;
    private string? _pending;
    private bool _ready;
    private bool _suspended;
    private bool _configured=true;
    private readonly bool _topologyAware;
    public DisplaySwitchSession(DisplaySessionInfo initial,bool topologyAware=false){_topologyAware=topologyAware;_state=DisplayProtocol.Validate(initial,topologyAware);}
    public DisplaySessionInfo Snapshot {get{lock(_sync)return DisplayProtocol.Validate(_state,_topologyAware);}}
    public long Generation {get{lock(_sync)return _state.Generation;}}
    public string Selected {get{lock(_sync)return _state.Selected;}}
    public bool Unavailable {get{lock(_sync)return _state.Unavailable;}}
    public string? Pending {get{lock(_sync)return _pending;}}
    public bool Ready {get{lock(_sync)return _ready&&_configured&&_pending is null&&!_suspended&&!_state.Unavailable;}}
    public bool Configured{get{lock(_sync)return _configured&&!_suspended&&!_state.Unavailable;}}
    public void Request(string id,long generation,Action release)
    {_=TryRequest(id,generation,release);}
    public bool TryRequest(string id,long generation,Action release)
    {
        lock(_sync)
        {
            if(_topologyAware&&(generation<_state.Generation||_suspended))return false;
            if(!_ready&&!(_topologyAware&&_state.Unavailable)||_pending is not null||generation!=_state.Generation||!_state.Allowed.Contains(id,StringComparer.Ordinal)||_state.Generation==1_000_000)throw new InvalidDataException("Unauthorized or concurrent display switch");
            _ready=false;release();_pending=id;return true;
        }
    }
    public DisplaySessionInfo Commit(string id,Action activate)
    {
        lock(_sync)
        {
            if(_pending!=id)throw new InvalidDataException("Display switch has no matching request");
            activate();_state=_state with{Selected=id,Generation=_state.Generation+1,Unavailable=false};_pending=null;_configured=!_topologyAware;return DisplayProtocol.Validate(_state,_topologyAware);
        }
    }
    public DisplaySessionInfo? CommitIfPending(string id,Action activate)
    {lock(_sync){if(_suspended||_pending!=id)return null;return Commit(id,activate);}}
    public void SuspendTopology(Action release)
    {lock(_sync){if(!_topologyAware)throw new IOException("Display topology refresh was not negotiated");if(_suspended)return;_ready=false;_configured=false;_pending=null;_suspended=true;release();}}
    public DisplaySessionInfo ApplyTopology(DisplaySessionInfo update,Action activate)
    {
        update=DisplayProtocol.Validate(update,true);
        lock(_sync){if(!_topologyAware||!_suspended||update.Generation!=_state.Generation+1)throw new InvalidDataException("Unexpected topology commit");activate();_state=update;_pending=null;_ready=false;_configured=false;_suspended=false;return DisplayProtocol.Validate(_state,true);}
    }
    public bool ConfirmConfiguration(long generation)
    {lock(_sync){if(!_topologyAware||generation!=_state.Generation||_pending is not null||_suspended||_state.Unavailable)return false;_configured=true;return true;}}
    public bool Confirm(long generation)
    {lock(_sync){if(generation!=_state.Generation||_pending is not null||_suspended||_state.Unavailable||!_configured)return false;_ready=true;return true;}}
    public bool TryInput(long generation,Action inject)
    {lock(_sync){if(!_ready||!_configured||_pending is not null||_suspended||_state.Unavailable||generation!=_state.Generation)return false;inject();return true;}}
}
