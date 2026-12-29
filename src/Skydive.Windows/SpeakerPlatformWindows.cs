using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using NAudio.CoreAudioApi;
using Skydive.Core;

namespace Skydive.Windows;

/// <summary>
/// Windows WASAPI capture endpoint metadata collector and <see cref="AudioDeviceBucket"/> resolver (macOS PR #136).
/// Reads structural WASAPI <see cref="MMDevice"/> properties, <see cref="DeviceTopology"/> connector type/adapter ID,
/// and bounded Win32 CfgMgr32 PnP parent device IDs, delegating classification to the pure Core classifier
/// <see cref="AudioDeviceBucket.ClassifyWindowsEndpoint"/>. Always fails closed to <see cref="AudioDeviceBucket.Unknown"/>
/// on COM, access, or missing-metadata failures (NEVER falls back to <see cref="AudioDeviceBucket.BuiltInMic"/>).
/// </summary>
public static class WasapiAudioDeviceBucketResolver
{
    // Win32 DEVPKEY_Device_EnumeratorName ({A45C254E-DF1C-4EFD-8020-67D146A850E0}, PID 24)
    private static readonly PropertyKey PkeyDeviceEnumeratorName =
        new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 24);

    private const uint CrSuccess = 0;
    private const uint CmLocateDevnodeNormal = 0x00000000;
    private const int MaxPnpWalkDepth = 8;

    /// <summary>
    /// Resolves the <see cref="AudioDeviceBucket"/> for the current Windows default capture endpoint
    /// (<see cref="DataFlow.Capture"/>, <see cref="Role.Console"/>). Fail-closed to <see cref="AudioDeviceBucket.Unknown"/>.
    /// </summary>
    public static AudioDeviceBucket ResolveCurrentDefaultCaptureBucket()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using MMDevice device = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
            return ResolveFromDevice(device);
        }
        catch
        {
            return AudioDeviceBucket.Unknown;
        }
    }

    /// <summary>
    /// Resolves the <see cref="AudioDeviceBucket"/> directly from an already-opened WASAPI capture <see cref="MMDevice"/>
    /// (binding voiceprint scoring/enrollment to the exact endpoint being captured).
    /// </summary>
    public static AudioDeviceBucket ResolveFromDevice(MMDevice? device)
    {
        if (device is null)
            return AudioDeviceBucket.Unknown;

        try
        {
            WindowsAudioEndpointMetadata metadata = CollectMetadata(device);
            return AudioDeviceBucket.ClassifyWindowsEndpoint(metadata);
        }
        catch
        {
            return AudioDeviceBucket.Unknown;
        }
    }

    internal static WindowsAudioEndpointMetadata CollectMetadata(MMDevice device)
    {
        string? endpointId;
        try { endpointId = device.ID; }
        catch { return new WindowsAudioEndpointMetadata(QuerySucceeded: false); }

        if (string.IsNullOrWhiteSpace(endpointId))
            return new WindowsAudioEndpointMetadata(QuerySucceeded: false);

        PropertyStore props;
        try { props = device.Properties; }
        catch { return new WindowsAudioEndpointMetadata(QuerySucceeded: false); }
        if (props is null)
            return new WindowsAudioEndpointMetadata(QuerySucceeded: false);

        bool criticalReadFailed = false;
        string? controllerDeviceId = ReadStringPropertyStrict(props, PropertyKeys.PKEY_Device_ControllerDeviceId, ref criticalReadFailed);
        string? enumeratorName = ReadStringPropertyStrict(props, PkeyDeviceEnumeratorName, ref criticalReadFailed);
        string? jackSubTypeGuid = ReadStringPropertyStrict(props, PropertyKeys.PKEY_AudioEndpoint_JackSubType, ref criticalReadFailed);
        uint? rawFormFactor = ReadUIntPropertyStrict(props, PropertyKeys.PKEY_AudioEndpoint_FormFactor, ref criticalReadFailed);
        if (criticalReadFailed)
            return new WindowsAudioEndpointMetadata(QuerySucceeded: false);

        string? instanceId = TryRead(() => device.InstanceId) ??
                             ReadOptionalStringProperty(props, PropertyKeys.PKEY_Device_InstanceId);
        string? friendlyName = TryRead(() => device.FriendlyName);
        string? deviceFriendlyName = TryRead(() => device.DeviceFriendlyName) ??
                                     ReadOptionalStringProperty(props, PropertyKeys.PKEY_DeviceInterface_FriendlyName);
        string? deviceDesc = ReadOptionalStringProperty(props, PropertyKeys.PKEY_Device_DeviceDesc);
        WindowsAudioEndpointFormFactor formFactor = MapFormFactor(rawFormFactor);

        string? connectedToDeviceId = null;
        WindowsAudioConnectorType connectorType = WindowsAudioConnectorType.Unknown;
        if (!TryReadTopologyInfo(device, out connectedToDeviceId, out connectorType))
            return new WindowsAudioEndpointMetadata(QuerySucceeded: false);

        var pnpAncestors = new List<string>(MaxPnpWalkDepth);
        AppendPnpChain(pnpAncestors, controllerDeviceId);
        AppendPnpChain(pnpAncestors, connectedToDeviceId);
        AppendPnpChain(pnpAncestors, instanceId);

        return new WindowsAudioEndpointMetadata(
            QuerySucceeded: true,
            EndpointId: endpointId,
            InstanceId: instanceId,
            ControllerDeviceId: controllerDeviceId,
            ConnectedToDeviceId: connectedToDeviceId,
            EnumeratorName: enumeratorName,
            DeviceDescription: deviceDesc,
            InterfaceFriendlyName: deviceFriendlyName,
            FriendlyName: friendlyName,
            JackSubTypeGuid: jackSubTypeGuid,
            FormFactor: formFactor,
            ConnectorType: connectorType,
            PnpAncestorDeviceIds: pnpAncestors);
    }

    private static bool TryReadTopologyInfo(
        MMDevice device,
        out string? connectedToDeviceId,
        out WindowsAudioConnectorType connectorType)
    {
        connectedToDeviceId = null;
        connectorType = WindowsAudioConnectorType.Unknown;

        try
        {
            DeviceTopology topology = device.DeviceTopology;
            if (topology is null || topology.ConnectorCount == 0)
                return true;

            Connector endpointConnector = topology.GetConnector(0);
            if (endpointConnector is null)
                return true;

            if (endpointConnector.IsConnected)
            {
                connectedToDeviceId = endpointConnector.ConnectedToDeviceId;
                Connector? remoteConnector = endpointConnector.ConnectedTo;
                if (remoteConnector is not null)
                    connectorType = MapConnectorType(remoteConnector.Type);
            }

            if (connectorType == WindowsAudioConnectorType.Unknown)
                connectorType = MapConnectorType(endpointConnector.Type);
            return true;
        }
        catch (COMException ex) when (unchecked((uint)ex.HResult) == 0x80004002 || unchecked((uint)ex.HResult) == 0x80070490)
        {
            // E_NOINTERFACE / E_NOTFOUND: virtual/minimal endpoints may lack a topology interface.
            return true;
        }
        catch
        {
            // Access denied or unexpected COM failure reading topology -> fail closed.
            return false;
        }
    }

    private static WindowsAudioEndpointFormFactor MapFormFactor(uint? raw) => raw switch
    {
        null or 10 => WindowsAudioEndpointFormFactor.Unknown, // Absent or explicit UnknownFormFactor (10)
        0 => WindowsAudioEndpointFormFactor.RemoteNetworkDevice,
        1 => WindowsAudioEndpointFormFactor.OtherNonMicrophone, // Speakers — explicitly conflicting with BuiltInMic
        2 => WindowsAudioEndpointFormFactor.LineLevel,
        3 => WindowsAudioEndpointFormFactor.Headphones,
        4 => WindowsAudioEndpointFormFactor.Microphone,
        5 => WindowsAudioEndpointFormFactor.Headset,
        6 => WindowsAudioEndpointFormFactor.Handset,
        7 or 8 or 9 => WindowsAudioEndpointFormFactor.DigitalDisplayOrPassthrough,
        _ => WindowsAudioEndpointFormFactor.OtherNonMicrophone
    };

    private static WindowsAudioConnectorType MapConnectorType(ConnectorType raw) => raw switch
    {
        ConnectorType.PhysicalInternal => WindowsAudioConnectorType.PhysicalInternal,
        ConnectorType.PhysicalExternal => WindowsAudioConnectorType.PhysicalExternal,
        ConnectorType.SoftwareIo => WindowsAudioConnectorType.SoftwareIo,
        ConnectorType.SoftwareFixed => WindowsAudioConnectorType.SoftwareFixed,
        ConnectorType.Network => WindowsAudioConnectorType.Network,
        _ => WindowsAudioConnectorType.Unknown
    };

    private static string? ReadStringPropertyStrict(PropertyStore props, PropertyKey key, ref bool failed)
    {
        try
        {
            if (!props.Contains(key))
                return null;
            object? val = props[key].Value;
            return val switch
            {
                string s => s,
                Guid g => g.ToString("B"),
                _ => val?.ToString()
            };
        }
        catch
        {
            failed = true;
            return null;
        }
    }

    private static uint? ReadUIntPropertyStrict(PropertyStore props, PropertyKey key, ref bool failed)
    {
        try
        {
            if (!props.Contains(key))
                return null;
            object? val = props[key].Value;
            switch (val)
            {
                case uint u:
                    return u;
                case int i when i >= 0:
                    return (uint)i;
                case ushort us:
                    return us;
                case short s when s >= 0:
                    return (uint)s;
                default:
                    // Present property with unexpected/corrupted non-uint type -> fail closed!
                    failed = true;
                    return null;
            }
        }
        catch
        {
            failed = true;
            return null;
        }
    }

    private static string? ReadOptionalStringProperty(PropertyStore props, PropertyKey key)
    {
        try
        {
            if (!props.Contains(key))
                return null;
            object? val = props[key].Value;
            return val switch
            {
                string s => s,
                Guid g => g.ToString("B"),
                _ => val?.ToString()
            };
        }
        catch
        {
            return null;
        }
    }

    private static T? TryRead<T>(Func<T> getter)
    {
        try { return getter(); }
        catch { return default; }
    }

    private static void AppendPnpChain(List<string> destination, string? startingDeviceId)
    {
        string? normalized = NormalizePnpInstanceId(startingDeviceId);
        if (string.IsNullOrEmpty(normalized))
            return;

        try
        {
            if (CM_Locate_DevNodeW(out uint devInst, normalized, CmLocateDevnodeNormal) != CrSuccess)
                return;

            uint current = devInst;
            for (int depth = 0; depth < MaxPnpWalkDepth; depth++)
            {
                string? id = TryGetDevNodeId(current);
                if (!string.IsNullOrWhiteSpace(id) &&
                    !destination.Contains(id, StringComparer.OrdinalIgnoreCase))
                {
                    destination.Add(id);
                }

                if (CM_Get_Parent(out uint parent, current, 0) != CrSuccess || parent == 0 || parent == current)
                    break;
                current = parent;
            }
        }
        catch
        {
            // Best-effort PnP parent inspection.
        }
    }

    private static string? NormalizePnpInstanceId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        string trimmed = raw.Trim();
        // DeviceTopology ConnectedToDeviceId often starts with "\\?\hdaudio#..." or "{2}.\\?\..."
        int slashIdx = trimmed.IndexOf(@"\\?\", StringComparison.Ordinal);
        if (slashIdx >= 0)
        {
            string iface = trimmed[(slashIdx + 4)..];
            int guidIdx = iface.IndexOf("#{", StringComparison.Ordinal);
            if (guidIdx > 0)
                iface = iface[..guidIdx];
            return iface.Replace('#', '\\');
        }

        // Plain PnP device instance ID contains a backslash (e.g. "USB\VID_...\..." or "SWD\MMDEVAPI\...").
        return trimmed.Contains('\\') ? trimmed : null;
    }

    private static string? TryGetDevNodeId(uint devInst)
    {
        if (CM_Get_Device_ID_Size(out uint len, devInst, 0) != CrSuccess || len == 0 || len > 2048)
            return null;

        var buf = new char[len + 1];
        if (CM_Get_Device_IDW(devInst, buf, (uint)buf.Length, 0) != CrSuccess)
            return null;

        int nullIdx = Array.IndexOf(buf, '\0');
        return nullIdx >= 0 ? new string(buf, 0, nullIdx) : new string(buf);
    }

    [DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);

    [DllImport("CfgMgr32.dll")]
    private static extern uint CM_Get_Parent(out uint pdnDevInst, uint dnDevInst, uint ulFlags);

    [DllImport("CfgMgr32.dll")]
    private static extern uint CM_Get_Device_ID_Size(out uint pulLen, uint dnDevInst, uint ulFlags);

    [DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_IDW(uint dnDevInst, [Out] char[] buffer, uint bufferLen, uint ulFlags);
}

/// <summary>
/// Windows-native private atomic file storage for <see cref="SpeakerProfileStore"/> (macOS PR #136 POSIX <c>0600</c> parity):
/// <list type="bullet">
/// <item>Rejects reparse points on target file and parent directory;</item>
/// <item>Creates same-directory temp files directly with a protected owner-only NTFS DACL (zero exposure window);</item>
/// <item>Writes with <see cref="FileOptions.WriteThrough"/> + <see cref="FileStream.Flush(bool)"/> (<c>flushToDisk: true</c>);</item>
/// <item>Uses non-overwriting <see cref="File.Move(string, string, bool)"/> on first creation and <see cref="File.Replace(string, string, string?, bool)"/> (with strict target ACL validation and <c>ignoreMetadataErrors: false</c>) on updates;</item>
/// <item>Refuses to read or replace files whose DACL grants access to any non-owner SID.</item>
/// </list>
/// </summary>
public sealed class WindowsPrivateSpeakerProfileStorage : ISpeakerProfileFileStorage
{
    private const FileSystemRights TempFileCreateRights =
        FileSystemRights.ReadData |
        FileSystemRights.WriteData |
        FileSystemRights.AppendData |
        FileSystemRights.ReadExtendedAttributes |
        FileSystemRights.WriteExtendedAttributes |
        FileSystemRights.ReadAttributes |
        FileSystemRights.WriteAttributes |
        FileSystemRights.Delete |
        FileSystemRights.ReadPermissions |
        FileSystemRights.ChangePermissions |
        FileSystemRights.Synchronize;

    public static WindowsPrivateSpeakerProfileStorage Instance { get; } = new();

    /// <summary>
    /// Creates a <see cref="SpeakerProfileStore"/> backed by <see cref="WindowsPrivateSpeakerProfileStorage"/>.
    /// </summary>
    public static SpeakerProfileStore CreateStore(
        string? storagePath = null,
        SpeakerProfileStore.Configuration? configuration = null,
        bool loadFromDisk = true) =>
        new(storagePath, configuration, loadFromDisk, Instance);

    public byte[]? ReadAllBytesIfExists(string path)
    {
        string fullPath = Path.GetFullPath(path);
        ValidateParentDirectorySafe(fullPath, createIfMissing: false);

        if (!DefaultAtomicSpeakerProfileFileStorage.TryGetExistingFileAttributes(fullPath, out FileAttributes attrs))
            return null;

        RejectReparsePointOrDirectory(fullPath, attrs);
        ValidatePrivateOwnerOnlyFileAcl(fullPath);
        return File.ReadAllBytes(fullPath);
    }

    public void WriteAtomicPrivate(string path, byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        string fullPath = Path.GetFullPath(path);
        string parentDir = ValidateParentDirectorySafe(fullPath, createIfMissing: true);

        FileSecurity ownerOnlyFileSecurity = CreateOwnerOnlyFileSecurity();
        string tempPath = Path.Combine(parentDir, $".{Path.GetFileName(fullPath)}.tmp.{Guid.NewGuid():N}");
        bool committed = false;

        try
        {
            var tempInfo = new FileInfo(tempPath);
            using (FileStream fs = FileSystemAclExtensions.Create(
                tempInfo,
                FileMode.CreateNew,
                TempFileCreateRights,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.WriteThrough,
                ownerOnlyFileSecurity))
            {
                fs.Write(payload, 0, payload.Length);
                fs.Flush(flushToDisk: true);
            }

            if (DefaultAtomicSpeakerProfileFileStorage.TryGetExistingFileAttributes(fullPath, out FileAttributes existingAttrs))
            {
                ReplaceExistingValidatedTarget(tempPath, fullPath, existingAttrs);
            }
            else
            {
                try
                {
                    File.Move(tempPath, fullPath, overwrite: false);
                }
                catch (IOException) when (DefaultAtomicSpeakerProfileFileStorage.TryGetExistingFileAttributes(fullPath, out FileAttributes racedAttrs))
                {
                    ReplaceExistingValidatedTarget(tempPath, fullPath, racedAttrs);
                }
            }

            committed = true;
        }
        finally
        {
            if (!committed)
            {
                try
                {
                    if (DefaultAtomicSpeakerProfileFileStorage.TryGetExistingFileAttributes(tempPath, out _))
                        File.Delete(tempPath);
                }
                catch
                {
                    // Clean up only the temp file created by this invocation.
                }
            }
        }
    }

    public void DeleteIfExists(string path)
    {
        string fullPath = Path.GetFullPath(path);
        DefaultAtomicSpeakerProfileFileStorage.RejectReparsePointAncestors(fullPath);

        if (!DefaultAtomicSpeakerProfileFileStorage.TryGetExistingFileAttributes(fullPath, out FileAttributes attrs))
            return;

        RejectReparsePointOrDirectory(fullPath, attrs);
        try
        {
            File.Delete(fullPath);
        }
        catch (FileNotFoundException)
        {
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    internal static FileSecurity CreateOwnerOnlyFileSecurity()
    {
        SecurityIdentifier currentUser = GetCurrentUserSid();
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            currentUser,
            FileSystemRights.FullControl,
            AccessControlType.Allow));
        return security;
    }

    internal static DirectorySecurity CreateOwnerOnlyDirectorySecurity()
    {
        SecurityIdentifier currentUser = GetCurrentUserSid();
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            currentUser,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        return security;
    }

    internal static bool IsOwnerOnlyPrivateFileAcl(string path)
    {
        try
        {
            ValidatePrivateOwnerOnlyFileAcl(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void ReplaceExistingValidatedTarget(string tempPath, string fullPath, FileAttributes existingAttrs)
    {
        RejectReparsePointOrDirectory(fullPath, existingAttrs);
        ValidatePrivateOwnerOnlyFileAcl(fullPath);
        File.Replace(tempPath, fullPath, destinationBackupFileName: null, ignoreMetadataErrors: false);
    }

    private static string ValidateParentDirectorySafe(string fullFilePath, bool createIfMissing)
    {
        string? parentDir = Path.GetDirectoryName(fullFilePath);
        if (string.IsNullOrWhiteSpace(parentDir))
            throw new IOException("Speaker profile path has no parent directory.");

        // Validate EVERY existing ancestor directory up to volume root for reparse points.
        DefaultAtomicSpeakerProfileFileStorage.RejectReparsePointAncestors(fullFilePath);

        if (DefaultAtomicSpeakerProfileFileStorage.TryGetExistingFileAttributes(parentDir, out FileAttributes parentAttrs))
        {
            if ((parentAttrs & FileAttributes.Directory) == 0)
                throw new IOException($"Speaker profile parent path is not a directory: {parentDir}");
            if ((parentAttrs & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException($"Refusing to access speaker profile reparse point: {parentDir}");
            return parentDir;
        }

        if (!createIfMissing)
            return parentDir;

        // Apply owner-only DirectorySecurity ONLY when creating a brand-new dedicated directory
        // (never mutate ACLs on pre-existing shared directories like %TEMP% or %LocalAppData%).
        if (IsDedicatedPrivateDirectoryCandidate(parentDir))
            FileSystemAclExtensions.CreateDirectory(CreateOwnerOnlyDirectorySecurity(), parentDir);
        else
            Directory.CreateDirectory(parentDir);

        DefaultAtomicSpeakerProfileFileStorage.RejectReparsePointAncestors(fullFilePath);
        return parentDir;
    }

    private static void RejectReparsePointOrDirectory(string path, FileAttributes attrs)
    {
        if ((attrs & FileAttributes.ReparsePoint) != 0 || (attrs & FileAttributes.Directory) != 0)
            throw new UnauthorizedAccessException($"Refusing to access speaker profile reparse point or directory: {path}");
    }

    private static bool IsDedicatedPrivateDirectoryCandidate(string dirPath)
    {
        string full = Path.GetFullPath(dirPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? root = Path.GetPathRoot(full)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            return false;

        string tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string localAppData = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string userProfile = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        return !string.Equals(full, tempRoot, StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(full, localAppData, StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(full, userProfile, StringComparison.OrdinalIgnoreCase);
    }

    private static void ValidatePrivateOwnerOnlyFileAcl(string fullPath)
    {
        SecurityIdentifier currentUser = GetCurrentUserSid();
        var fileInfo = new FileInfo(fullPath);
        FileSecurity security = fileInfo.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);

        if (!security.AreAccessRulesProtected)
            throw new UnauthorizedAccessException("Speaker profile file DACL is not protected against inherited permissions.");

        IdentityReference? owner = security.GetOwner(typeof(SecurityIdentifier));
        if (owner is not SecurityIdentifier ownerSid || !ownerSid.Equals(currentUser))
            throw new UnauthorizedAccessException("Speaker profile file is not owned by the current user.");

        AuthorizationRuleCollection rules = security.GetAccessRules(
            includeExplicit: true,
            includeInherited: true,
            typeof(SecurityIdentifier));

        bool hasOwnerRule = false;
        foreach (AuthorizationRule rule in rules)
        {
            if (rule is not FileSystemAccessRule fsRule)
                continue;
            if (fsRule.IsInherited)
                throw new UnauthorizedAccessException("Speaker profile file contains inherited ACEs.");

            if (fsRule.IdentityReference is not SecurityIdentifier sid)
                throw new UnauthorizedAccessException("Speaker profile file contains an unresolved ACE identity.");

            if (fsRule.AccessControlType == AccessControlType.Allow)
            {
                if (!sid.Equals(currentUser))
                    throw new UnauthorizedAccessException("Speaker profile file grants access to a non-owner SID.");
                hasOwnerRule = true;
            }
        }

        if (!hasOwnerRule)
            throw new UnauthorizedAccessException("Speaker profile file has no owner access rule.");
    }

    private static SecurityIdentifier GetCurrentUserSid()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return identity.User
            ?? throw new UnauthorizedAccessException("Unable to resolve current Windows user SID.");
    }
}

/// <summary>
/// On-demand, zero-polling Windows process &amp; visible top-level window snapshot collector for
/// <see cref="ActiveCallHintDetector"/> (macOS PR #139). Excludes Skydive's own process, hidden,
/// minimized, and DWM-cloaked windows, and never logs raw window titles or participant names.
/// </summary>
public static class WindowsActiveCallHintSnapshotCollector
{
    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;
    private const int DwmwaCloaked = 14;

    public static ActiveCallEnvironmentSnapshot CollectLiveSnapshot()
    {
        try
        {
            int ownPid = Environment.ProcessId;
            var runningNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pidToName = new Dictionary<int, string>();

            Process[] processes;
            try { processes = Process.GetProcesses(); }
            catch { return ActiveCallEnvironmentSnapshot.Empty; }

            for (int i = 0; i < processes.Length; i++)
            {
                using Process proc = processes[i];
                try
                {
                    if (proc.Id == ownPid || proc.Id <= 0)
                        continue;
                    string name = proc.ProcessName;
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        runningNames.Add(name);
                        pidToName[proc.Id] = name;
                    }
                }
                catch
                {
                    // Skip inaccessible / exited processes without escalating permissions.
                }
            }

            var windows = new List<ActiveCallWindowSummary>();
            nint shell = GetShellWindow();
            _ = EnumWindows((hwnd, _) =>
            {
                if (hwnd == 0 || hwnd == shell || !IsWindowVisible(hwnd) || IsIconic(hwnd))
                    return true;
                if ((GetWindowLongW(hwnd, GwlExStyle) & WsExToolWindow) != 0)
                    return true;
                if (DwmGetWindowAttribute(hwnd, DwmwaCloaked, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                    return true;
                if (GetWindowThreadProcessId(hwnd, out int pid) == 0 || pid <= 0 || pid == ownPid)
                    return true;
                if (!pidToName.TryGetValue(pid, out string? procName) || string.IsNullOrWhiteSpace(procName))
                    return true;

                int len = GetWindowTextLengthW(hwnd);
                if (len <= 0 || len > 512)
                    return true;

                var sb = new System.Text.StringBuilder(len + 1);
                if (GetWindowTextW(hwnd, sb, sb.Capacity) > 0)
                {
                    string title = sb.ToString().Trim();
                    if (title.Length > 0)
                        windows.Add(new ActiveCallWindowSummary(procName, title, IsMinimized: false));
                }
                return true;
            }, 0);

            return new ActiveCallEnvironmentSnapshot(runningNames, windows, HasActiveCommunicationsAudioElsewhere: false);
        }
        catch
        {
            return ActiveCallEnvironmentSnapshot.Empty;
        }
    }

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint hwnd);

    [DllImport("user32.dll")]
    private static extern nint GetShellWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(nint hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(nint hwnd, System.Text.StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern int GetWindowLongW(nint hwnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out int processId);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);
}
