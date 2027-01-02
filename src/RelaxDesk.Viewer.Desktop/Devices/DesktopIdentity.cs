using System.Security.Cryptography;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Desktop;

// Keep the same key across recovery attempts. A pending enrollment belongs only
// to this connection until the verified host record has been committed.
internal sealed class DesktopIdentity : IDisposable
{
    private readonly CngKey _key;
    private bool _pending;
    internal Guid? Id { get; }

    internal DesktopIdentity(SavedComputer? saved, bool remember)
    {
        Id = saved?.Id ?? (remember ? Guid.NewGuid() : null);
        _pending = saved is null && Id.HasValue;
        _key = Id is Guid id ? WindowsDeviceKey.OpenDesktopHost(id) : CngKey.Create(CngAlgorithm.ECDsaP256);
    }

    internal ECDsa Open() => new ECDsaCng(_key);
    internal void Committed() => _pending = false;

    public void Dispose()
    {
        using (_key)
            if (_pending) _key.Delete();
    }
}
