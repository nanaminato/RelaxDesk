using System.Diagnostics;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Windows.Display;

namespace RelaxDesk.Host.Media;

internal sealed class HostDisplaySession
{
    private readonly object _sync=new();
    private readonly bool _synthetic,_scripted,_fixedTopology;
    private readonly DisplayInfo[] _originalCatalog;
    private readonly DisplayTopologyAuthorization? _authorization;
    private readonly DisplayRefreshBudget _refreshBudget=new();
    private readonly DisplayMetadataRecovery _metadataRecovery=new();
    private readonly long _refreshStart=Stopwatch.GetTimestamp();
    private WindowsDisplaySelection? _active;
    private DisplayInfo[] _catalog;
    private bool _needsRefresh;
    private bool _readAfterModeChange;
    private ResolutionFixture? _resolutionFixture;
    private long _scriptStart;
    public int Version{get;}
    public bool TopologyEnabled=>Version==DisplayProtocol.TopologyVersion;
    public DisplaySwitchSession Switch {get;}
    public WindowsDisplaySelection? Active=>Volatile.Read(ref _active);
    public bool NeedsRefresh=>Volatile.Read(ref _needsRefresh);
    public HostDisplaySession(WindowsDisplaySelection? initial,string? syntheticSelection=null,int requestedVersion=DisplayProtocol.TopologyVersion,bool scripted=false,DisplayInfo[]? syntheticTopology=null,bool fixedTopology=false,
        bool independentOnly=false)
    {
        _synthetic=initial is null;_scripted=scripted;_active=initial;
        _fixedTopology=fixedTopology;
        _catalog=initial?.Topology??syntheticTopology??[
            new("test-primary",new(0,0,640,360),0,96,96,true,false,new string('A',64)),
            new("test-left",new(-640,0,640,360),0,144,144,false,false,new string('B',64)),
            new("test-portrait",new(640,0,360,640),90,192,192,false,false,new string('C',64))];
        _originalCatalog=_catalog.ToArray();string selected=initial?.Device??syntheticSelection??"all";
        string[] allowed = selected == "all" ? _catalog.Select(d => d.Id).Append("all").ToArray() :
            independentOnly ? _catalog.Select(d => d.Id).ToArray() : [selected];
        var state=new DisplaySessionInfo(_catalog,allowed,selected,1);
        if(requestedVersion!=DisplayProtocol.TopologyVersion||!DisplayTopologyAuthorization.CanTrack(state))throw new InvalidDataException("Current display topology identity required");
        Version=DisplayProtocol.TopologyVersion;
        _authorization=TopologyEnabled?new(state):null;Switch=new(state,TopologyEnabled);
    }
    public void Request(string id,long generation,Action release)
    {
        lock(_sync)if(Switch.TryRequest(id,generation,release))_authorization?.Prefer(Switch.Snapshot,id);
    }
    internal HostResolutionLease CreateResolutionFixture()
    {
        if (!_synthetic || _fixedTopology || _scripted) throw new InvalidOperationException();
        _resolutionFixture = new ResolutionFixture(_originalCatalog);
        return new HostResolutionLease(_resolutionFixture);
    }

    public bool TryChangeResolution(HostResolutionLease lease, Packet request, Func<bool> authorized, Action release)
    {
        lock (_sync)
        {
            if (!Switch.Ready || _needsRefresh || (_synthetic && _resolutionFixture == null) || _fixedTopology) return false;
            return lease.TryChange(Switch.Snapshot, request, authorized, () =>
            {
                _readAfterModeChange = true;
                Volatile.Write(ref _needsRefresh, true);
                Switch.SuspendTopology(release);
            });
        }
    }
    public DisplaySessionInfo? Commit(string id)
    {lock(_sync)return Switch.CommitIfPending(id,()=>Volatile.Write(ref _active,_synthetic?null:new WindowsDisplaySelection(_catalog,id)));}
    public void Observe(DisplayInfo[] observed,Action release)
    {
        lock(_sync)
        {
            if(DisplayTopologyAuthorization.Same(_catalog,observed))return;
            if(!TopologyEnabled)throw new DisplayTopologyChangedException(observed);
            Switch.SuspendTopology(release);Volatile.Write(ref _needsRefresh,true);
        }
    }
    public DisplaySessionInfo? TryRefresh(DisplayInfo[] observed)
    {
        lock(_sync)
        {
            if(!_refreshBudget.TryBegin(Stopwatch.GetElapsedTime(_refreshStart)))return null;
            // The producer may have enumerated the old layout before waiting on our lock.
            if (_readAfterModeChange)
            {
                observed = CurrentTopology();
                _readAfterModeChange = false;
            }
            var update=_authorization!.Reconcile(observed,Switch.Generation+1);
            var result=Switch.ApplyTopology(update,()=>{_catalog=observed.ToArray();Volatile.Write(ref _active,_synthetic||update.Unavailable?null:new WindowsDisplaySelection(_catalog,update.Selected));});
            Volatile.Write(ref _needsRefresh,false);return result;
        }
    }
    public DisplayInfo[] CurrentTopology()
    {
        if(!_synthetic && !_fixedTopology)
        {
            try{var current=WindowsDisplays.Enumerate(false,true);lock(_sync)_metadataRecovery.Success();return current;}
            catch(DisplayMetadataUnavailableException)when(TopologyEnabled){RecordMetadataFailure();return [];}
        }
        if (_resolutionFixture != null) return _resolutionFixture.ReadTopology();
        if(!_scripted)return _originalCatalog;
        if(_scriptStart==0&&Switch.Ready)_scriptStart=Stopwatch.GetTimestamp();
        int stage=_scriptStart==0?0:(int)(Stopwatch.GetElapsedTime(_scriptStart).TotalSeconds/4);
        var p=_originalCatalog[0];var l=_originalCatalog[1];var r=_originalCatalog[2];
        var unapproved=new DisplayInfo("test-new",new(1000,0,480,360),0,96,96,false,false,new string('D',64));
        return stage switch{
            0=>_originalCatalog,
            1=>[p with{Bounds=new(0,0,800,360),DpiX=144,DpiY=144},l,r with{Bounds=new(800,0,360,640)}],
            2=>[p,r],
            3=>[],
            4=>[unapproved with{Id="test-primary",Primary=true,Bounds=new(0,0,480,360)}],
            5=>[p,l,r,unapproved],
            _=>_originalCatalog
        };
    }
    public void MetadataUnavailable(Action release)
    {
        lock(_sync)
        {
            RecordMetadataFailure();
            Switch.SuspendTopology(release);Volatile.Write(ref _needsRefresh,true);
        }
    }
    public void Invalidate(Action release)
    {lock(_sync){Switch.SuspendTopology(release);Volatile.Write(ref _needsRefresh,true);}}

    private void RecordMetadataFailure()
    {lock(_sync)if(!TopologyEnabled||!_metadataRecovery.Failure(Stopwatch.GetElapsedTime(_refreshStart)))throw new IOException("Display metadata recovery exceeded three seconds");}
    public DisplayBounds Bounds{get{var state=Switch.Snapshot;return DisplayTopology.Select(state.Displays,state.Selected);}}
}
