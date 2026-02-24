using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

namespace WinMqttAgent;

internal sealed class SingleInstanceGuard : IDisposable
{
    private const string InstanceMutexName = @"Global\WinMqttAgent.Instance";

    private readonly Mutex _instanceMutex;
    private bool _ownsMutex;

    private SingleInstanceGuard(Mutex instanceMutex)
    {
        _instanceMutex = instanceMutex;
        _ownsMutex = true;
    }

    public static SingleInstanceGuard? Acquire(TimeSpan waitTimeout)
    {
        var instanceMutex = CreateOrOpenMutex(InstanceMutexName);
        if (instanceMutex is null)
        {
            return null;
        }

        var ownsMutex = WaitMutex(instanceMutex, waitTimeout);
        if (!ownsMutex)
        {
            instanceMutex.Dispose();
            return null;
        }

        return new SingleInstanceGuard(instanceMutex);
    }

    public void Dispose()
    {
        if (_ownsMutex)
        {
            try
            {
                _instanceMutex.ReleaseMutex();
            }
            catch
            {
                // ignore release failures
            }
            finally
            {
                _ownsMutex = false;
            }
        }

        _instanceMutex.Dispose();
    }

    private static Mutex? CreateOrOpenMutex(string name)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                return new Mutex(false, name);
            }

            var security = new MutexSecurity();
            var worldSid = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
            security.AddAccessRule(new MutexAccessRule(
                worldSid,
                MutexRights.Synchronize | MutexRights.Modify | MutexRights.ReadPermissions,
                AccessControlType.Allow));

            return MutexAcl.Create(false, name, out _, security);
        }
        catch (UnauthorizedAccessException)
        {
            try
            {
                return Mutex.OpenExisting(name);
            }
            catch
            {
                return null;
            }
        }
        catch
        {
            return null;
        }
    }

    private static bool WaitMutex(Mutex mutex, TimeSpan timeout)
    {
        try
        {
            return mutex.WaitOne(timeout);
        }
        catch (AbandonedMutexException)
        {
            return true;
        }
    }
}
