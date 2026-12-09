using RelaxDesk.Core.Media;

namespace RelaxDesk.Core.Display;

public sealed class DisplayViewerSession
{
    private readonly object _sync=new();
    private DisplaySessionInfo _state;
    private string? _pending;
    private bool _ready;
    private readonly DisplayTopologyAuthorization? _authorization;
    private readonly HashSet<string> _resumeTargets=[];
    public DisplayViewerSession(DisplaySessionInfo initial,bool topologyAware=false)
    {_state=DisplayProtocol.Validate(initial);if(topologyAware){_authorization=new(_state);_resumeTargets.Add(_authorization.Preferred);}}
    public DisplaySessionInfo Snapshot{get{lock(_sync)return DisplayProtocol.Validate(_state,_authorization is not null);}}
    public long Generation{get{lock(_sync)return _state.Generation;}}
    public bool Ready{get{lock(_sync)return _ready&&_pending is null&&!_state.Unavailable;}}
    public bool CanSelect{get{lock(_sync)return _pending is null&&(_ready||_state.Unavailable&&_state.Allowed.Length>0);}}
    public long Begin(string id)
    {
        lock(_sync)
        {
            if(!CanSelect||!_state.Allowed.Contains(id,StringComparer.Ordinal))throw new InvalidOperationException("Display selection unavailable");
            if(_authorization is not null)_resumeTargets.Add(DisplayTopologyAuthorization.Target(_state,id));
            _ready=false;_pending=id;return _state.Generation;
        }
    }
    public void Receive(DisplaySessionInfo update)
    {
        update=DisplayProtocol.Validate(update);
        lock(_sync)
        {
            if(_pending!=update.Selected||update.Generation!=_state.Generation+1||!_state.Displays.SequenceEqual(update.Displays)||!_state.Allowed.SequenceEqual(update.Allowed))throw new InvalidDataException("Unsolicited display state or changed scope");
            _state=update;_pending=null;_ready=false;
            if(_authorization is not null){_authorization.Prefer(_state,_state.Selected);_resumeTargets.Clear();_resumeTargets.Add(_authorization.Preferred);}
        }
    }
    public void ReceiveTopology(DisplaySessionInfo update)
    {
        update=DisplayProtocol.Validate(update,true);
        lock(_sync)
        {
            if(_authorization is null||update.Generation!=_state.Generation+1)throw new InvalidDataException("Unnegotiated/replayed display topology update");
            _authorization.ValidateScope(update);
            if(!update.Unavailable)
            {
                string target=DisplayTopologyAuthorization.Target(update,update.Selected);
                if(!_resumeTargets.Contains(target))throw new InvalidDataException("Topology update selected an unrelated display");
                _authorization.Prefer(update,update.Selected);_resumeTargets.Clear();_resumeTargets.Add(target);
            }
            _state=update;_pending=null;_ready=false;
        }
    }
    public bool AcceptFrame(MediaFrame frame, int? maximumHeight = null)
    {
        lock(_sync)
        {
            if(frame.DisplayGeneration<_state.Generation)return false;
            if(frame.DisplayGeneration>_state.Generation)
            {if(_authorization is not null||_pending is not null&&frame.DisplayGeneration==_state.Generation+1)return false;throw new InvalidDataException("Unsolicited media display generation");}
            if(_pending is not null||_state.Unavailable)return false;
            var bounds=DisplayTopology.Select(_state.Displays,_state.Selected);
            var expected = maximumHeight is null ? (bounds.Width, bounds.Height) :
                VideoSettingsProtocol.EncodedSize(bounds.Width, bounds.Height, maximumHeight);
            if ((frame.Width, frame.Height) != expected)
                throw new InvalidDataException("Media does not match selected display geometry");
            return true;
        }
    }
    public bool Presented(long generation)
    {lock(_sync){if(_pending is not null||_state.Unavailable||_state.Generation!=generation||_ready)return false;_ready=true;return true;}}
}
