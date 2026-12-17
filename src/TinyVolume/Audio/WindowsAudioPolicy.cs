using System.Runtime.InteropServices;

namespace TinyVolume.Audio;

// Windows exposes these settings through its own mixer but has no public setters for other apps.
// Keep the ABI dependencies here so a feature failure leaves the Core Audio controls available.
internal sealed class WindowsAudioPolicy : IDisposable
{
    private const string PolicyClass = "Windows.Media.Internal.AudioPolicyConfig";
    private const string RenderInterface = "#{e6327cad-dcec-4949-ae8a-991e976a79d2}";
    private const int NoAppAudioPreference = unchecked((int)0x80070057);
    private const int SetPreferredSlot = 25;
    private const int GetPreferredSlot = 26;
    private static readonly Guid PolicyClassId = new("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9");
    private static readonly Guid CurrentFactoryId = new("AB3D4648-E242-459F-B02F-541C70306324");
    private static readonly Guid OlderFactoryId = new("2A59116D-6C4F-45E0-A74F-707E3FEF9258");
    private IDefaultEndpointPolicy? _defaultPolicy;
    private nint _applicationPolicy;
    private bool _initializedRuntime;

    internal void SetDefault(string endpointId, string? previousConsole)
    {
        _defaultPolicy ??= (IDefaultEndpointPolicy)Activator.CreateInstance(Type.GetTypeFromCLSID(PolicyClassId, throwOnError: true)!)!;
        _defaultPolicy.SetDefaultEndpoint(endpointId, AudioRole.Console);
        try
        {
            _defaultPolicy.SetDefaultEndpoint(endpointId, AudioRole.Multimedia);
        }
        catch (Exception failure) when (CoreAudioNative.IsInteropFailure(failure))
        {
            if (previousConsole is null)
            {
                throw new InvalidOperationException("Windows set the general output but could not also set the multimedia output.", failure);
            }

            try
            {
                _defaultPolicy.SetDefaultEndpoint(previousConsole, AudioRole.Console);
            }
            catch (Exception rollbackFailure) when (CoreAudioNative.IsInteropFailure(rollbackFailure))
            {
                throw new InvalidOperationException("Windows could not finish changing the default output or restore the previous output.", new AggregateException(failure, rollbackFailure));
            }

            throw;
        }
    }

    internal void SetPreferred(uint processId, string? endpointId)
    {
        var factory = GetApplicationPolicy();
        var vtable = Marshal.ReadIntPtr(factory);
        // These are absolute native slots, including IInspectable. .NET 10 does not project the
        // internal WinRT factory. See SoundSwitch's AudioPolicyConfig for the native ABI reference.
        var set = Marshal.GetDelegateForFunctionPointer<SetPreferredEndpoint>(Marshal.ReadIntPtr(vtable, SetPreferredSlot * nint.Size));
        var get = Marshal.GetDelegateForFunctionPointer<GetPreferredEndpoint>(Marshal.ReadIntPtr(vtable, GetPreferredSlot * nint.Size));

        nint previousConsole = 0;
        nint destination = 0;
        try
        {
            var read = get(factory, processId, DataFlow.Render, AudioRole.Console, out previousConsole);
            if (read != CoreAudioNative.NoDefaultEndpoint && read != NoAppAudioPreference)
            {
                ThrowPolicyError(read);
            }

            if (endpointId is not null)
            {
                destination = CreateHString($@"\\?\SWD#MMDEVAPI#{endpointId}{RenderInterface}");
            }

            ThrowPolicyError(set(factory, processId, DataFlow.Render, AudioRole.Console, destination));
            var result = set(factory, processId, DataFlow.Render, AudioRole.Multimedia, destination);
            if (result < 0)
            {
                var rollback = set(factory, processId, DataFlow.Render, AudioRole.Console, previousConsole);
                if (rollback < 0)
                {
                    throw new InvalidOperationException("Windows could not finish changing the app output or restore its previous setting.", Marshal.GetExceptionForHR(result));
                }

                ThrowPolicyError(result);
            }
        }
        finally
        {
            WindowsDeleteString(destination);
            WindowsDeleteString(previousConsole);
        }
    }

    private static void ThrowPolicyError(int result)
    {
        if (result < 0)
        {
            throw new COMException("The Windows audio policy call failed.", result);
        }
    }

    private nint GetApplicationPolicy()
    {
        if (_applicationPolicy != 0)
        {
            return _applicationPolicy;
        }

        if (!_initializedRuntime)
        {
            Marshal.ThrowExceptionForHR(RoInitialize(1 /* RO_INIT_MULTITHREADED */));
            _initializedRuntime = true;
        }

        var className = CreateHString(PolicyClass);
        try
        {
            var result = RoGetActivationFactory(className, in CurrentFactoryId, out _applicationPolicy);
            if (result == unchecked((int)0x80004002) /* E_NOINTERFACE */)
            {
                result = RoGetActivationFactory(className, in OlderFactoryId, out _applicationPolicy);
            }

            Marshal.ThrowExceptionForHR(result);
            return _applicationPolicy;
        }
        finally
        {
            WindowsDeleteString(className);
        }
    }

    public void Dispose()
    {
        CoreAudioNative.Release(_defaultPolicy);
        _defaultPolicy = null;
        if (_applicationPolicy != 0)
        {
            Marshal.Release(_applicationPolicy);
            _applicationPolicy = 0;
        }

        if (_initializedRuntime)
        {
            RoUninitialize();
            _initializedRuntime = false;
        }
    }

    private static nint CreateHString(string value)
    {
        Marshal.ThrowExceptionForHR(WindowsCreateString(value, (uint)value.Length, out var handle));
        return handle;
    }

    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDefaultEndpointPolicy
    {
        void GetMixFormat();
        void GetDeviceFormat();
        void ResetDeviceFormat();
        void SetDeviceFormat();
        void GetProcessingPeriod();
        void SetProcessingPeriod();
        void GetShareMode();
        void SetShareMode();
        void GetPropertyValue();
        void SetPropertyValue();
        void SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string endpointId, AudioRole role);
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int SetPreferredEndpoint(nint instance, uint processId, DataFlow flow, AudioRole role, nint endpointId);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int GetPreferredEndpoint(nint instance, uint processId, DataFlow flow, AudioRole role, out nint endpointId);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoInitialize(uint mode);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern void RoUninitialize();

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoGetActivationFactory(nint className, in Guid interfaceId, out nint factory);

    [DllImport("combase.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string value, uint length, out nint handle);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(nint handle);
}
