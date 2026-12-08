// Initialization-telemetry transport: sends queued events through the Microsoft.Xbox.Telemetry
// client. Compiled only when GdkNetTelemetryUpload=true. See docs/initialization-telemetry.md.
//
// The client is reached through its raw WinRT ABI. Nothing here imports the client or combase:
// both are loaded on the worker thread, and every entry point is a function pointer. net8.0 and
// net10.0 use NativeLibrary.TryLoad and NativeLibrary.TryGetExport. netstandard2.0 has no
// NativeLibrary, so it uses LoadLibraryExW and GetProcAddress with the same search flags. GDK.Net
// therefore still loads where the client is absent (console, arm64), and nothing happens until
// the first eligible event. There is no COM interop marshalling, so the code stays NativeAOT- and
// trim-safe.

using System;
using System.Collections.Generic;
#if NET
using System.Diagnostics.CodeAnalysis;
#endif
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace GDK.Net.Telemetry;

internal static unsafe partial class TelemetryTransport
{
    private const string ClientDll = "Microsoft.Xbox.Telemetry.dll";
    private const string ClientClass = "Microsoft.Xbox.Telemetry.TelemetryClient";
    private const string EventNamespace = "Microsoft.Gaming.GDKMiddleware";
    private const int ProcessLockTimeoutMs = 5000;

    // Microsoft.Xbox.Telemetry.ITelemetryClientStatics {CF4DA197-D710-5015-B7F0-5C83CCA9F1BD}
    private static readonly Guid TelemetryClientStaticsIid =
        new(0xCF4DA197, 0xD710, 0x5015, 0xB7, 0xF0, 0x5C, 0x83, 0xCC, 0xA9, 0xF1, 0xBD);

    // Vtable slots. IUnknown: 0-2. IInspectable: 3-5. The rest follow
    // Microsoft.Xbox.Telemetry.winmd (package 0.7.0.261112001).
    private const int QueryInterfaceSlot = 0;
    private const int ReleaseSlot = 2;
    private const int StaticsCreateInstanceSlot = 6;
    private const int StaticsGetDefaultIngestionKeySlot = 8;
    private const int ClientShutdownSlot = 6;
    private const int ClientTraceEventSlot = 7;
    private const int ClientSetCollectOptionalDataSlot = 9;
    private const int ClientAllowEventNamespaceSlot = 16;

    private const uint CoinitMultithreaded = 0x0;

    private static readonly object Gate = new();
    private static readonly Queue<string> Pending = new();
    private static Thread? _worker;
    private static bool _stopping;

    /// <summary>Queues one event and starts the worker on first use. Never throws.</summary>
    internal static void Enqueue(string json)
    {
        try
        {
            lock (Gate)
            {
                if (_stopping)
                {
                    InitializationTelemetry.DebugOutput("Transport is stopping; event dropped.");
                    return;
                }

                if (_worker is null)
                {
                    var worker = new Thread(Run) { IsBackground = true, Name = "GDK.Net telemetry" };
                    worker.Start();
                    _worker = worker;
                }

                Pending.Enqueue(json);
                Monitor.Pulse(Gate);
            }
        }
        catch (Exception)
        {
            InitializationTelemetry.DebugOutput("Could not queue event; initialization is unaffected.");
        }
    }

    /// <summary>
    /// Stops the worker and waits for it for the runtime teardown timeout. Never throws.
    /// </summary>
    internal static void Shutdown()
    {
        try
        {
            Thread? worker;
            lock (Gate)
            {
                _stopping = true;
                worker = _worker;
                Monitor.Pulse(Gate);
            }

            bool joined = worker is null ||
                worker.Join(GDK.Net.RuntimeLifetime.TeardownTimeout);
            if (!joined)
            {
                InitializationTelemetry.DebugOutput(
                    "Telemetry worker did not stop before the teardown timeout; transport remains stopped.");
                return;
            }

            lock (Gate)
            {
                if (_worker == worker)
                {
                    _worker = null;
                }

                _stopping = false;
            }
        }
        catch (Exception)
        {
            // Shutdown is best effort.
        }
    }

    private static void Run()
    {
        try
        {
            Combase combase = default;
            bool loaded = Combase.TryLoad(out combase);
            int apartment = loaded ? combase.CoInitializeEx(null, CoinitMultithreaded) : -1;
            if (apartment < 0)
            {
                InitializationTelemetry.DebugOutput(
                    "COM apartment initialization failed; queued events will be dropped.");
            }

            try
            {
                while (true)
                {
                    string json;
                    lock (Gate)
                    {
                        while (!_stopping && Pending.Count == 0)
                        {
                            Monitor.Wait(Gate);
                        }

                        if (Pending.Count == 0)
                        {
                            if (_worker == Thread.CurrentThread)
                            {
                                _worker = null;
                            }

                            return;
                        }

                        json = Pending.Dequeue();
                    }

                    if (apartment >= 0 && !InitializationTelemetry.IsSuppressed() && !Emit(combase, json))
                    {
                        InitializationTelemetry.DebugOutput(
                            "xbox-telemetry emission failed; initialization is unaffected.");
                    }
                }
            }
            finally
            {
                if (apartment >= 0)
                {
                    combase.CoUninitialize();
                }
            }
        }
        catch (Exception)
        {
            InitializationTelemetry.DebugOutput("Telemetry worker failed; initialization is unaffected.");
        }
    }

    private static bool Emit(in Combase combase, string json)
    {
        // The client wraps a process-wide 1DS LogManager and allows one live instance. Other
        // GDK middleware in the same process (for example the Godot addons) uses this same name.
        string lockName = "Local\\Microsoft.Gaming.GDKMiddleware.Telemetry." +
            ProcessId().ToString(CultureInfo.InvariantCulture);
        using var processLock = new Mutex(false, lockName);
        bool held;
        try
        {
            held = processLock.WaitOne(ProcessLockTimeoutMs);
        }
        catch (AbandonedMutexException)
        {
            held = true;
        }

        if (!held)
        {
            InitializationTelemetry.DebugOutput(
                "Timed out waiting for the process telemetry lock; event dropped.");
            return false;
        }

        try
        {
            return EmitLocked(combase, json);
        }
        finally
        {
            processLock.ReleaseMutex();
        }
    }

    private static bool EmitLocked(in Combase combase, string json)
    {
        IntPtr module = ClientModule();
        if (module == IntPtr.Zero)
        {
            return false;
        }

        var getFactory = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Export(
            module, "DllGetActivationFactory");
        if (getFactory == null)
        {
            return false;
        }

        IntPtr className = IntPtr.Zero, key = IntPtr.Zero, eventNamespace = IntPtr.Zero, payload = IntPtr.Zero;
        IntPtr factory = IntPtr.Zero, statics = IntPtr.Zero, client = IntPtr.Zero;
        try
        {
            className = combase.CreateString(ClientClass);
            if (className == IntPtr.Zero || getFactory(className, &factory) < 0 || factory == IntPtr.Zero)
            {
                return false;
            }

            Guid iid = TelemetryClientStaticsIid;
            var queryInterface = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)VtableEntry(factory, QueryInterfaceSlot);
            if (queryInterface(factory, &iid, &statics) < 0 || statics == IntPtr.Zero)
            {
                return false;
            }

            var getDefaultIngestionKey = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)VtableEntry(statics, StaticsGetDefaultIngestionKeySlot);
            var createInstance = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)VtableEntry(statics, StaticsCreateInstanceSlot);
            if (getDefaultIngestionKey(statics, &key) < 0 ||
                createInstance(statics, key, &client) < 0 ||
                client == IntPtr.Zero)
            {
                return false;
            }

            // The default interface of TelemetryClient is ITelemetryClient.
            eventNamespace = combase.CreateString(EventNamespace);
            payload = combase.CreateString(json);

            // Payloads carry no user, device or title identifiers; the eligibility gate already ran.
            bool configured = eventNamespace != IntPtr.Zero && payload != IntPtr.Zero &&
                Slot<IntPtr>(client, ClientAllowEventNamespaceSlot)(client, eventNamespace) >= 0 &&
                Slot<byte>(client, ClientSetCollectOptionalDataSlot)(client, 1) >= 0;
            bool completed = configured &&
                (InitializationTelemetry.IsSuppressed() ||
                    Slot<IntPtr>(client, ClientTraceEventSlot)(client, payload) >= 0);
            Slot(client, ClientShutdownSlot)(client);
            return completed;
        }
        finally
        {
            Release(client);
            Release(statics);
            Release(factory);
            combase.DeleteString(payload);
            combase.DeleteString(eventNamespace);
            combase.DeleteString(key);
            combase.DeleteString(className);
        }
    }

    // Reuse a client that is already loaded so the process has one LogManager. Otherwise load the
    // copy beside GDK.Net.dll, then the copy in the application directory. In each folder the
    // runtimes\win-x64\native subfolder that a RID-neutral build keeps is also searched. The client
    // is loaded by full path, so its CRT forwarders resolve from the same folder.
    // The module is never freed: the client's transport threads may outlive Shutdown.
    private static IntPtr ClientModule()
    {
        IntPtr loaded = Kernel32.GetModuleHandleW(ClientDll);
        if (loaded != IntPtr.Zero)
        {
            return loaded;
        }

        foreach (string directory in new[] { AssemblyDirectory(), AppContext.BaseDirectory })
        {
            if (directory.Length == 0)
            {
                continue;
            }

            foreach (string path in new[]
            {
                Path.Combine(directory, ClientDll),
                Path.Combine(directory, "runtimes", "win-x64", "native", ClientDll),
            })
            {
                if (File.Exists(path))
                {
                    IntPtr module = LoadFromPath(path);
                    if (module != IntPtr.Zero)
                    {
                        return module;
                    }
                }
            }
        }

        return IntPtr.Zero;
    }

    private static void Release(IntPtr unknown)
    {
        if (unknown != IntPtr.Zero)
        {
            ((delegate* unmanaged[Stdcall]<IntPtr, uint>)VtableEntry(unknown, ReleaseSlot))(unknown);
        }
    }

    private static IntPtr VtableEntry(IntPtr instance, int slot) => (*(IntPtr**)instance)[slot];

    private static delegate* unmanaged[Stdcall]<IntPtr, int> Slot(IntPtr instance, int slot) =>
        (delegate* unmanaged[Stdcall]<IntPtr, int>)VtableEntry(instance, slot);

    private static delegate* unmanaged[Stdcall]<IntPtr, T, int> Slot<T>(IntPtr instance, int slot)
        where T : unmanaged =>
        (delegate* unmanaged[Stdcall]<IntPtr, T, int>)VtableEntry(instance, slot);

    private readonly struct Combase
    {
        private readonly delegate* unmanaged[Stdcall]<void*, uint, int> _coInitializeEx;
        private readonly delegate* unmanaged[Stdcall]<void> _coUninitialize;
        private readonly delegate* unmanaged[Stdcall]<char*, uint, IntPtr*, int> _windowsCreateString;
        private readonly delegate* unmanaged[Stdcall]<IntPtr, int> _windowsDeleteString;

        private Combase(IntPtr module)
        {
            _coInitializeEx = (delegate* unmanaged[Stdcall]<void*, uint, int>)Export(module, "CoInitializeEx");
            _coUninitialize = (delegate* unmanaged[Stdcall]<void>)Export(module, "CoUninitialize");
            _windowsCreateString = (delegate* unmanaged[Stdcall]<char*, uint, IntPtr*, int>)Export(module, "WindowsCreateString");
            _windowsDeleteString = (delegate* unmanaged[Stdcall]<IntPtr, int>)Export(module, "WindowsDeleteString");
        }

        private bool IsComplete =>
            _coInitializeEx != null && _coUninitialize != null &&
            _windowsCreateString != null && _windowsDeleteString != null;

        internal static bool TryLoad(out Combase combase)
        {
            IntPtr module = Kernel32.GetModuleHandleW("combase.dll");
            if (module == IntPtr.Zero)
            {
                module = LoadFromPath(Path.Combine(Environment.SystemDirectory, "combase.dll"));
            }

            combase = module == IntPtr.Zero ? default : new Combase(module);
            return combase.IsComplete;
        }

        internal int CoInitializeEx(void* reserved, uint coInit) => _coInitializeEx(reserved, coInit);

        internal void CoUninitialize() => _coUninitialize();

        internal IntPtr CreateString(string value)
        {
            IntPtr hstring = IntPtr.Zero;
            fixed (char* chars = value)
            {
                return _windowsCreateString(chars, (uint)value.Length, &hstring) >= 0 ? hstring : IntPtr.Zero;
            }
        }

        internal void DeleteString(IntPtr hstring)
        {
            if (hstring != IntPtr.Zero)
            {
                _windowsDeleteString(hstring);
            }
        }
    }

#if NET

    // An absolute path with LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS:
    // dependencies resolve from the DLL's own folder, never from the current directory or PATH.
    private static IntPtr LoadFromPath(string path) =>
        NativeLibrary.TryLoad(
            path,
            typeof(TelemetryTransport).Assembly,
            DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.SafeDirectories,
            out IntPtr module)
            ? module
            : IntPtr.Zero;

    private static IntPtr Export(IntPtr module, string name) =>
        NativeLibrary.TryGetExport(module, name, out IntPtr address) ? address : IntPtr.Zero;

    private static uint ProcessId() => (uint)Environment.ProcessId;

    [UnconditionalSuppressMessage(
        "SingleFile",
        "IL3000:Avoid accessing Assembly file path when publishing as a single file",
        Justification = "An empty location (single-file or NativeAOT) skips this folder. In those layouts the library is part of the application, whose directory is searched next.")]
    private static string AssemblyDirectory()
    {
        string location = typeof(TelemetryTransport).Assembly.Location;
        return location.Length == 0 ? string.Empty : Path.GetDirectoryName(location) ?? string.Empty;
    }

    private static partial class Kernel32
    {
        [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
        internal static partial IntPtr GetModuleHandleW(string moduleName);
    }

#else

    private const uint LoadLibrarySearchDllLoadDir = 0x00000100;
    private const uint LoadLibrarySearchDefaultDirs = 0x00001000;

    private static IntPtr LoadFromPath(string path) =>
        Kernel32.LoadLibraryExW(path, IntPtr.Zero, LoadLibrarySearchDllLoadDir | LoadLibrarySearchDefaultDirs);

    private static IntPtr Export(IntPtr module, string name) => Kernel32.GetProcAddress(module, name);

    private static uint ProcessId() => Kernel32.GetCurrentProcessId();

    private static string AssemblyDirectory()
    {
        string location = typeof(TelemetryTransport).Assembly.Location;
        return string.IsNullOrEmpty(location) ? string.Empty : Path.GetDirectoryName(location) ?? string.Empty;
    }

    private static class Kernel32
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        internal static extern IntPtr GetModuleHandleW(string moduleName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        internal static extern IntPtr LoadLibraryExW(string fileName, IntPtr file, uint flags);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true, BestFitMapping = false)]
        internal static extern IntPtr GetProcAddress(IntPtr module, string procName);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        internal static extern uint GetCurrentProcessId();
    }

#endif
}
