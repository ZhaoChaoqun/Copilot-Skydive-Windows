using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Skydive.Core;

/// <summary>
/// Per-device acoustic route category isolating Owner voiceprint prototypes across incompatible microphones.
/// <see cref="Unknown"/> is intentionally the zero default (fail-closed).
/// </summary>
public enum AudioDeviceBucketKind
{
    Unknown = 0,
    BuiltInMic = 1,
    BluetoothHfp = 2,
    ExternalUsb = 3,
    VirtualOrOther = 4
}

/// <summary>
/// Windows WASAPI endpoint form factor subset aligned with Win32 <c>EndpointFormFactor</c>
/// (<c>PKEY_AudioEndpoint_FormFactor</c>).
/// </summary>
public enum WindowsAudioEndpointFormFactor
{
    Unknown = 0,
    RemoteNetworkDevice = 1,
    Microphone = 2,
    Headset = 3,
    Handset = 4,
    LineLevel = 5,
    Headphones = 6,
    DigitalDisplayOrPassthrough = 7,
    OtherNonMicrophone = 8
}

/// <summary>
/// Windows WASAPI hardware topology connector type aligned with Win32 <c>ConnectorType</c>.
/// </summary>
public enum WindowsAudioConnectorType
{
    Unknown = 0,
    PhysicalInternal = 1,
    PhysicalExternal = 2,
    SoftwareIo = 3,
    SoftwareFixed = 4,
    Network = 5
}

/// <summary>
/// Pure structured metadata collected from a Windows WASAPI capture <c>MMDevice</c> and its PnP/topology chain.
/// </summary>
public sealed record WindowsAudioEndpointMetadata(
    bool QuerySucceeded,
    string? EndpointId = null,
    string? InstanceId = null,
    string? ControllerDeviceId = null,
    string? ConnectedToDeviceId = null,
    string? EnumeratorName = null,
    string? DeviceDescription = null,
    string? InterfaceFriendlyName = null,
    string? FriendlyName = null,
    string? JackSubTypeGuid = null,
    WindowsAudioEndpointFormFactor FormFactor = WindowsAudioEndpointFormFactor.Unknown,
    WindowsAudioConnectorType ConnectorType = WindowsAudioConnectorType.Unknown,
    IReadOnlyList<string>? PnpAncestorDeviceIds = null);

/// <summary>
/// Immutable per-device acoustic bucket isolating Owner voiceprints across microphones (macOS PR #136).
/// Canonical <see cref="BucketKey"/> values match macOS 1:1:
/// <c>built_in_mic</c>, <c>bluetooth_hfp</c>, <c>external_usb:&lt;uid&gt;</c>, <c>other:&lt;uid&gt;</c>, <c>unknown_device</c>.
/// </summary>
public readonly struct AudioDeviceBucket : IEquatable<AudioDeviceBucket>
{
    private readonly string? _uid;

    private AudioDeviceBucket(AudioDeviceBucketKind kind, string? uid = null)
    {
        Kind = kind;
        _uid = kind is AudioDeviceBucketKind.ExternalUsb or AudioDeviceBucketKind.VirtualOrOther
            ? SanitizeUid(uid)
            : null;
    }

    public AudioDeviceBucketKind Kind { get; }
    public string? Uid => _uid;

    public static AudioDeviceBucket Unknown => new(AudioDeviceBucketKind.Unknown);
    public static AudioDeviceBucket BuiltInMic => new(AudioDeviceBucketKind.BuiltInMic);
    public static AudioDeviceBucket BluetoothHfp => new(AudioDeviceBucketKind.BluetoothHfp);
    public static AudioDeviceBucket ExternalUsb(string uid) => new(AudioDeviceBucketKind.ExternalUsb, uid);
    public static AudioDeviceBucket VirtualOrOther(string uid) => new(AudioDeviceBucketKind.VirtualOrOther, uid);

    public bool IsUnknown => Kind == AudioDeviceBucketKind.Unknown;

    /// <summary>Stable canonical key used in JSON persistence and telemetry.</summary>
    public string BucketKey => Kind switch
    {
        AudioDeviceBucketKind.BuiltInMic => "built_in_mic",
        AudioDeviceBucketKind.BluetoothHfp => "bluetooth_hfp",
        AudioDeviceBucketKind.ExternalUsb => $"external_usb:{_uid ?? "default"}",
        AudioDeviceBucketKind.VirtualOrOther => $"other:{_uid ?? "default"}",
        _ => "unknown_device"
    };

    /// <summary>
    /// Computes a collision-resistant, privacy-safe 32-hex lowercase SHA-256 prefix for an opaque
    /// Windows endpoint identifier so raw hardware paths are neither truncated into collisions nor leaked to JSON.
    /// </summary>
    public static string CreateStableEndpointUidHash(string endpointId)
    {
        string normalized = (endpointId ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized.Length == 0)
            return "default";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant();
    }

    public static bool TryParseBucketKey(string? bucketKey, out AudioDeviceBucket bucket)
    {
        if (string.IsNullOrWhiteSpace(bucketKey))
        {
            bucket = Unknown;
            return false;
        }

        string trimmed = bucketKey.Trim();
        if (string.Equals(trimmed, "built_in_mic", StringComparison.Ordinal))
        {
            bucket = BuiltInMic;
            return true;
        }
        if (string.Equals(trimmed, "bluetooth_hfp", StringComparison.Ordinal))
        {
            bucket = BluetoothHfp;
            return true;
        }
        if (string.Equals(trimmed, "unknown_device", StringComparison.Ordinal))
        {
            bucket = Unknown;
            return true;
        }
        if (trimmed.StartsWith("external_usb:", StringComparison.Ordinal))
        {
            string uid = trimmed["external_usb:".Length..];
            if (uid.Length == 0)
            {
                bucket = Unknown;
                return false;
            }
            bucket = ExternalUsb(uid);
            return true;
        }
        if (trimmed.StartsWith("other:", StringComparison.Ordinal))
        {
            string uid = trimmed["other:".Length..];
            if (uid.Length == 0)
            {
                bucket = Unknown;
                return false;
            }
            bucket = VirtualOrOther(uid);
            return true;
        }

        bucket = Unknown;
        return false;
    }

    /// <summary>
    /// Classifies a Windows WASAPI capture endpoint strictly from positive hardware/bus/topology evidence.
    /// Never promotes <see cref="BuiltInMic"/> from <c>FriendlyName</c> or <c>Role.Console</c> alone, and
    /// always fails closed to <see cref="Unknown"/> on COM/query failures, missing endpoint ID, or missing/conflicting evidence.
    /// </summary>
    public static AudioDeviceBucket ClassifyWindowsEndpoint(WindowsAudioEndpointMetadata metadata)
    {
        if (metadata is null || !metadata.QuerySucceeded)
            return Unknown;

        string endpointId = (metadata.EndpointId ?? string.Empty).Trim();
        if (endpointId.Length == 0)
            return Unknown;

        string stableUid = CreateStableEndpointUidHash(endpointId);

        // Gather all structural hardware/bus/PnP tokens (excluding FriendlyName for bus attribution).
        var hardwareTokens = new List<string>(8);
        AddNonEmpty(hardwareTokens, metadata.EnumeratorName);
        AddNonEmpty(hardwareTokens, metadata.ControllerDeviceId);
        AddNonEmpty(hardwareTokens, metadata.ConnectedToDeviceId);
        if (metadata.PnpAncestorDeviceIds is not null)
        {
            for (int i = 0; i < metadata.PnpAncestorDeviceIds.Count; i++)
                AddNonEmpty(hardwareTokens, metadata.PnpAncestorDeviceIds[i]);
        }

        string enumUpper = (metadata.EnumeratorName ?? string.Empty).Trim().ToUpperInvariant();
        string descUpper = string.Join(" | ",
            new[] { metadata.DeviceDescription, metadata.InterfaceFriendlyName, metadata.FriendlyName }
                .Where(static s => !string.IsNullOrWhiteSpace(s))
                .Select(static s => s!.Trim().ToUpperInvariant()));

        // 1. Explicit virtual, remote, or redirected audio functions (highest precedence before hardware buses).
        if (metadata.FormFactor == WindowsAudioEndpointFormFactor.RemoteNetworkDevice ||
            metadata.ConnectorType == WindowsAudioConnectorType.Network ||
            HasVirtualOrRemoteEvidence(enumUpper, hardwareTokens, descUpper))
        {
            return VirtualOrOther(stableUid);
        }

        // 2. Bluetooth HFP / Hands-Free capture route (checked BEFORE USB so Bluetooth USB dongles never misclassify as USB mic!).
        if (ClassifyBluetoothRoute(enumUpper, hardwareTokens, descUpper, out bool isBluetoothBus))
        {
            return BluetoothHfp;
        }
        // Any non-HFP / unconfirmed Bluetooth capture bus (e.g. BTHLE without HFP evidence, or Bluetooth dongle)
        // MUST fail closed to Unknown rather than falling through to USB via an internal Bluetooth USB controller ancestor.
        if (isBluetoothBus)
        {
            return Unknown;
        }

        // 3. Confirmed USB audio function (including USB docks / USB-C hubs / Realtek USB audio).
        if (HasUsbAudioEvidence(enumUpper, hardwareTokens))
        {
            return ExternalUsb(stableUid);
        }

        // 4. Positive onboard audio bus (HDAUDIO / INTELAUDIO / Intel SST / AMD ACP / Qualcomm QCAUD/QCACX).
        if (HasOnboardAudioBusEvidence(enumUpper, hardwareTokens))
        {
            // External 3.5mm jack on an onboard codec is an external microphone/headset — never share BuiltInMic calibration.
            if (metadata.ConnectorType == WindowsAudioConnectorType.PhysicalExternal)
                return VirtualOrOther(stableUid);

            // Reject explicit non-internal-microphone form factors (e.g. Headset, Headphones, LineLevel, Handset).
            if (metadata.FormFactor is not (WindowsAudioEndpointFormFactor.Microphone or WindowsAudioEndpointFormFactor.Unknown))
                return Unknown;

            // Require positive physical-internal connector proof (SoftwareFixed alone is not physical-internal proof)
            // plus non-conflicting internal microphone form factor (explicit Microphone, or internal mic-array jack subtype).
            bool hasPhysicalInternalConnector = metadata.ConnectorType == WindowsAudioConnectorType.PhysicalInternal;
            bool hasInternalMicForm =
                metadata.FormFactor == WindowsAudioEndpointFormFactor.Microphone ||
                (metadata.FormFactor == WindowsAudioEndpointFormFactor.Unknown &&
                 IsInternalMicrophoneArrayJackSubType(metadata.JackSubTypeGuid));

            if (hasPhysicalInternalConnector && hasInternalMicForm)
                return BuiltInMic;

            // Missing or conflicting connector/form-factor evidence on an onboard bus -> fail closed to Unknown.
            return Unknown;
        }

        // Missing or unrecognized hardware/bus evidence (e.g. opaque SWD\MMDEVAPI with no controller/PnP chain) -> fail closed.
        return Unknown;
    }

    private static void AddNonEmpty(List<string> list, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            list.Add(value.Trim().ToUpperInvariant());
    }

    private static bool HasVirtualOrRemoteEvidence(
        string enumUpper,
        List<string> hardwareTokens,
        string descUpper)
    {
        if (enumUpper is "ROOT" or "RDP" or "TS" or "VDMAUDIO" or "VMBUS")
            return true;

        for (int i = 0; i < hardwareTokens.Count; i++)
        {
            string tok = hardwareTokens[i];
            if (tok.StartsWith("ROOT\\MEDIA", StringComparison.Ordinal) ||
                tok.StartsWith("ROOT\\SYSTEM", StringComparison.Ordinal) ||
                tok.StartsWith("SWD\\DRIVERENUM", StringComparison.Ordinal) ||
                tok.StartsWith("VMBUS\\", StringComparison.Ordinal) ||
                tok.Contains("RDPAUDIO", StringComparison.Ordinal) ||
                tok.Contains("CITRIX", StringComparison.Ordinal) ||
                tok.Contains("VMWARE", StringComparison.Ordinal) ||
                tok.Contains("VBCABLE", StringComparison.Ordinal) ||
                tok.Contains("VB-AUDIO", StringComparison.Ordinal) ||
                tok.Contains("VOICEMEETER", StringComparison.Ordinal) ||
                tok.Contains("STEAMAUDIO", StringComparison.Ordinal) ||
                tok.Contains("STEAMSTREAMING", StringComparison.Ordinal) ||
                tok.Contains("OBSVIRTUAL", StringComparison.Ordinal) ||
                tok.Contains("VIRTUALAUDIO", StringComparison.Ordinal) ||
                tok.Contains("TEAMS_AUDIO", StringComparison.Ordinal) ||
                tok.Contains("SCREAM", StringComparison.Ordinal))
            {
                return true;
            }
        }

        if (descUpper.Contains("VB-AUDIO", StringComparison.Ordinal) ||
            descUpper.Contains("CABLE OUTPUT", StringComparison.Ordinal) ||
            descUpper.Contains("VOICEMEETER", StringComparison.Ordinal) ||
            descUpper.Contains("STEAM STREAMING", StringComparison.Ordinal) ||
            descUpper.Contains("MICROSOFT TEAMS AUDIO", StringComparison.Ordinal) ||
            descUpper.Contains("REMOTE AUDIO", StringComparison.Ordinal) ||
            descUpper.Contains("VIRTUAL AUDIO", StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }

    private static bool ClassifyBluetoothRoute(
        string enumUpper,
        List<string> hardwareTokens,
        string descUpper,
        out bool sawBluetoothBus)
    {
        if (enumUpper is "BTHHFENUM" or "BTHHFPAUDIO")
        {
            sawBluetoothBus = true;
            return true;
        }

        bool sawClassicBt = enumUpper is "BTHENUM" or "BTH";
        bool sawLeBt = enumUpper == "BTHLE";
        bool sawExplicitHfp = false;

        for (int i = 0; i < hardwareTokens.Count; i++)
        {
            string tok = hardwareTokens[i];
            bool isClassicToken = tok.StartsWith("BTHENUM\\", StringComparison.Ordinal) ||
                                  tok.StartsWith("BTH\\", StringComparison.Ordinal);
            bool isHfpEnumToken = tok.StartsWith("BTHHFENUM\\", StringComparison.Ordinal);
            bool isLeToken = tok.StartsWith("BTHLE\\", StringComparison.Ordinal);

            if (isHfpEnumToken || ((isClassicToken || isLeToken) && tok.Contains("BTHHFPAUDIO", StringComparison.Ordinal)))
            {
                sawBluetoothBus = true;
                return true;
            }

            if (isClassicToken)
            {
                sawClassicBt = true;
                // Strictly require Bluetooth namespace + full standard 128-bit HFP/HSP UUID.
                if (tok.Contains("0000111E-0000-1000-8000-00805F9B34FB", StringComparison.Ordinal) ||
                    tok.Contains("00001108-0000-1000-8000-00805F9B34FB", StringComparison.Ordinal))
                {
                    sawBluetoothBus = true;
                    return true;
                }
            }
            else if (isLeToken)
            {
                sawLeBt = true;
            }

            if ((isClassicToken || isLeToken) &&
                (tok.Contains("HANDS-FREE", StringComparison.Ordinal) ||
                 tok.Contains("HANDSFREE", StringComparison.Ordinal) ||
                 tok.Contains("HFP", StringComparison.Ordinal)))
            {
                sawExplicitHfp = true;
            }
        }

        sawBluetoothBus = sawClassicBt || sawLeBt;
        if (!sawClassicBt)
            return false;

        return sawExplicitHfp ||
               descUpper.Contains("HANDS-FREE", StringComparison.Ordinal) ||
               descUpper.Contains("HANDSFREE", StringComparison.Ordinal) ||
               descUpper.Contains("HFP", StringComparison.Ordinal);
    }

    private static bool HasUsbAudioEvidence(string enumUpper, List<string> hardwareTokens)
    {
        if (enumUpper is "USB" or "USBVIDEO" or "USBAUDIO")
            return true;

        for (int i = 0; i < hardwareTokens.Count; i++)
        {
            string tok = hardwareTokens[i];
            if (tok.StartsWith("USB\\", StringComparison.Ordinal) ||
                tok.Contains("USBAUDIO", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasOnboardAudioBusEvidence(string enumUpper, List<string> hardwareTokens)
    {
        if (enumUpper is "HDAUDIO" or "INTELAUDIO" or "ACP" or "QCAUD" or "QCACX" or "ACX")
            return true;

        for (int i = 0; i < hardwareTokens.Count; i++)
        {
            string tok = hardwareTokens[i];
            if (tok.StartsWith("HDAUDIO\\", StringComparison.Ordinal) ||
                tok.StartsWith("INTELAUDIO\\", StringComparison.Ordinal) ||
                tok.StartsWith("ACP\\", StringComparison.Ordinal) ||
                tok.StartsWith("QCAUD\\", StringComparison.Ordinal) ||
                tok.StartsWith("QCACX\\", StringComparison.Ordinal) ||
                tok.StartsWith("SOUNDWIRE\\", StringComparison.Ordinal) ||
                tok.Contains("INTCSST", StringComparison.Ordinal) ||
                tok.Contains("AMDAFD", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsInternalMicrophoneArrayJackSubType(string? jackSubTypeGuid)
    {
        if (string.IsNullOrWhiteSpace(jackSubTypeGuid))
            return false;
        string g = jackSubTypeGuid.Trim().Trim('{', '}').ToUpperInvariant();
        // Require explicit internal microphone-array KSNODETYPE (generic KSNODETYPE_MICROPHONE is not internal proof).
        return g is "DFF21BE5-F70F-11D0-B917-00A0C9223196"
            or "DFF21BE6-F70F-11D0-B917-00A0C9223196";
    }

    internal static string SanitizeUid(string? raw)
    {
        string trimmed = (raw ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return "default";

        var sb = new StringBuilder(Math.Min(trimmed.Length, 96));
        for (int i = 0; i < trimmed.Length && sb.Length < 96; i++)
        {
            char ch = trimmed[i];
            bool ok = (ch >= 'a' && ch <= 'z') ||
                      (ch >= 'A' && ch <= 'Z') ||
                      (ch >= '0' && ch <= '9') ||
                      ch is '.' or '_' or '-' or ':';
            sb.Append(ok ? ch : '_');
        }
        return sb.Length == 0 ? "default" : sb.ToString();
    }

    public bool Equals(AudioDeviceBucket other) =>
        Kind == other.Kind && string.Equals(_uid, other._uid, StringComparison.Ordinal);

    public override bool Equals(object? obj) => obj is AudioDeviceBucket other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(Kind, _uid ?? string.Empty);

    public static bool operator ==(AudioDeviceBucket left, AudioDeviceBucket right) => left.Equals(right);
    public static bool operator !=(AudioDeviceBucket left, AudioDeviceBucket right) => !left.Equals(right);

    public override string ToString() => BucketKey;
}

/// <summary>Speaker identity classification returned by <see cref="SpeakerProfileStore"/>.</summary>
public enum SpeakerLabelKind
{
    Unknown = 0,
    Owner = 1,
    Other = 2
}

public readonly struct SpeakerLabel : IEquatable<SpeakerLabel>
{
    private SpeakerLabel(SpeakerLabelKind kind, int otherId = 0)
    {
        Kind = kind;
        OtherId = kind == SpeakerLabelKind.Other ? Math.Max(1, otherId) : 0;
    }

    public SpeakerLabelKind Kind { get; }
    public int OtherId { get; }

    public static SpeakerLabel Unknown => new(SpeakerLabelKind.Unknown);
    public static SpeakerLabel Owner => new(SpeakerLabelKind.Owner);
    public static SpeakerLabel Other(int id) => new(SpeakerLabelKind.Other, id);

    public string DisplayTag => Kind switch
    {
        SpeakerLabelKind.Owner => "owner",
        SpeakerLabelKind.Other => $"other_{OtherId}",
        _ => "unknown"
    };

    public bool Equals(SpeakerLabel other) => Kind == other.Kind && OtherId == other.OtherId;
    public override bool Equals(object? obj) => obj is SpeakerLabel other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(Kind, OtherId);
    public static bool operator ==(SpeakerLabel left, SpeakerLabel right) => left.Equals(right);
    public static bool operator !=(SpeakerLabel left, SpeakerLabel right) => !left.Equals(right);
    public override string ToString() => DisplayTag;
}

/// <summary>
/// Soft confidence tier returned by <see cref="SpeakerProfileStore"/>.
/// Short utterances (<c>&lt; 1000 ms</c>), uncalibrated devices, overlapping speech, or incomplete
/// sliding-window coverage ALWAYS cap confidence at <see cref="Low"/>.
/// </summary>
public enum SpeakerMatchConfidence
{
    Low = 0,
    Medium = 1,
    High = 2
}

public static class SpeakerMatchConfidenceExtensions
{
    public static string ToWireValue(this SpeakerMatchConfidence confidence) => confidence switch
    {
        SpeakerMatchConfidence.High => "high",
        SpeakerMatchConfidence.Medium => "medium",
        _ => "low"
    };
}

/// <summary>Soft scoring output produced for every evaluated utterance.</summary>
public sealed record SpeakerMatchResult(
    SpeakerLabel SpeakerLabel,
    float Similarity,
    SpeakerMatchConfidence Confidence,
    bool IsCalibratedForDevice,
    int VoicedMs,
    AudioDeviceBucket DeviceBucket,
    AcousticProximityMetrics Proximity,
    bool OverlapDetected);

/// <summary>
/// Single L2-normalized 192-d Owner prototype vector persisted locally.
/// Privacy contract: contains ONLY numeric embedding floats + lightweight quality metadata
/// (never raw PCM audio, transcripts, or raw hardware paths).
/// </summary>
public sealed class OwnerVoicePrototype
{
    private readonly float[] _embedding;

    public OwnerVoicePrototype(
        float[] embedding,
        int sampleCount = 1,
        float qualityScore = 1.0f,
        double? updatedAtUnixSeconds = null)
    {
        ArgumentNullException.ThrowIfNull(embedding);
        _embedding = (float[])embedding.Clone();
        SampleCount = Math.Max(1, sampleCount);
        QualityScore = float.IsFinite(qualityScore) ? Math.Clamp(qualityScore, 0.0f, 1.0f) : 1.0f;
        UpdatedAtUnixSeconds = updatedAtUnixSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
    }

    /// <summary>Returns a defensive copy of the 192-d L2-normalized embedding vector.</summary>
    public float[] Embedding => (float[])_embedding.Clone();
    internal ReadOnlySpan<float> EmbeddingSpan => _embedding;
    public int SampleCount { get; }
    public float QualityScore { get; }
    public double UpdatedAtUnixSeconds { get; }
}

/// <summary>
/// Injectable storage abstraction so <see cref="SpeakerProfileStore"/> stays dependency-free in
/// <c>Skydive.Core</c> while <c>Skydive.Windows</c> enforces native owner-only NTFS DACLs,
/// reparse-point rejection, <c>WriteThrough + Flush(true)</c>, and atomic Move/Replace semantics.
/// </summary>
public interface ISpeakerProfileFileStorage
{
    /// <summary>Reads persisted JSON bytes if the file exists and passes security checks; returns <c>null</c> when missing.</summary>
    byte[]? ReadAllBytesIfExists(string path);

    /// <summary>Writes <paramref name="payload"/> atomically with private permissions and flushes to disk before committing.</summary>
    void WriteAtomicPrivate(string path, byte[] payload);

    /// <summary>Deletes <paramref name="path"/> if present; succeeds cleanly when missing and throws on I/O or access failure.</summary>
    void DeleteIfExists(string path);
}

/// <summary>
/// Default atomic file storage fallback for <c>Skydive.Core</c> (same-directory temp + <c>WriteThrough</c> +
/// <c>Flush(true)</c> + atomic <c>File.Move</c> / <c>File.Replace</c>). Production Windows hosts should inject
/// <c>WindowsPrivateSpeakerProfileStorage</c> for owner-only NTFS ACL creation.
/// </summary>
public sealed class DefaultAtomicSpeakerProfileFileStorage : ISpeakerProfileFileStorage
{
    public static DefaultAtomicSpeakerProfileFileStorage Instance { get; } = new();

    public byte[]? ReadAllBytesIfExists(string path)
    {
        string fullPath = Path.GetFullPath(path);
        RejectReparsePointAncestors(fullPath);
        if (!TryGetExistingFileAttributes(fullPath, out FileAttributes attrs))
            return null;
        if ((attrs & FileAttributes.ReparsePoint) != 0 || (attrs & FileAttributes.Directory) != 0)
            throw new UnauthorizedAccessException("Refusing to read speaker profiles through a reparse point or directory.");
        return File.ReadAllBytes(fullPath);
    }

    public void WriteAtomicPrivate(string path, byte[] payload)
    {
        string fullPath = Path.GetFullPath(path);
        string? parentDir = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(parentDir))
            throw new IOException("Speaker profile path has no parent directory.");

        RejectReparsePointAncestors(fullPath);
        Directory.CreateDirectory(parentDir);
        RejectReparsePointAncestors(fullPath);

        string tempPath = Path.Combine(parentDir, $".{Path.GetFileName(fullPath)}.tmp.{Guid.NewGuid():N}");
        bool committed = false;
        try
        {
            using (var fs = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.WriteThrough))
            {
                fs.Write(payload, 0, payload.Length);
                fs.Flush(flushToDisk: true);
            }

            if (TryGetExistingFileAttributes(fullPath, out FileAttributes existingAttrs))
            {
                if ((existingAttrs & FileAttributes.ReparsePoint) != 0 || (existingAttrs & FileAttributes.Directory) != 0)
                    throw new UnauthorizedAccessException("Refusing to replace a reparse point or directory.");
                File.Replace(tempPath, fullPath, destinationBackupFileName: null, ignoreMetadataErrors: false);
            }
            else
            {
                try
                {
                    File.Move(tempPath, fullPath, overwrite: false);
                }
                catch (IOException) when (TryGetExistingFileAttributes(fullPath, out FileAttributes racedAttrs))
                {
                    if ((racedAttrs & FileAttributes.ReparsePoint) != 0 || (racedAttrs & FileAttributes.Directory) != 0)
                        throw new UnauthorizedAccessException("Refusing to replace a reparse point or directory.");
                    File.Replace(tempPath, fullPath, destinationBackupFileName: null, ignoreMetadataErrors: false);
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
                    if (TryGetExistingFileAttributes(tempPath, out _))
                        File.Delete(tempPath);
                }
                catch
                {
                    // Best-effort cleanup of the temp file created by this call only.
                }
            }
        }
    }

    public void DeleteIfExists(string path)
    {
        string fullPath = Path.GetFullPath(path);
        RejectReparsePointAncestors(fullPath);
        if (!TryGetExistingFileAttributes(fullPath, out FileAttributes attrs))
            return;
        if ((attrs & FileAttributes.ReparsePoint) != 0 || (attrs & FileAttributes.Directory) != 0)
            throw new UnauthorizedAccessException("Refusing to delete speaker profiles through a reparse point or directory.");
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

    /// <summary>
    /// Queries file attributes directly without <see cref="File.Exists"/> so access-denied / I/O errors
    /// propagate honestly instead of silently pretending the file is absent.
    /// </summary>
    public static bool TryGetExistingFileAttributes(string fullPath, out FileAttributes attributes)
    {
        try
        {
            attributes = File.GetAttributes(fullPath);
            return true;
        }
        catch (FileNotFoundException)
        {
            attributes = default;
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            attributes = default;
            return false;
        }
    }

    public static void RejectReparsePointAncestors(string fullFilePath)
    {
        string? root = Path.GetPathRoot(fullFilePath)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? current = Path.GetDirectoryName(fullFilePath);
        while (!string.IsNullOrEmpty(current))
        {
            string trimmed = current.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(trimmed, root, StringComparison.OrdinalIgnoreCase))
                break;

            if (TryGetExistingFileAttributes(current, out FileAttributes dirAttrs) &&
                (dirAttrs & FileAttributes.ReparsePoint) != 0)
            {
                throw new UnauthorizedAccessException($"Refusing to traverse reparse point ancestor: {current}");
            }

            string? parent = Path.GetDirectoryName(trimmed);
            if (string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                break;
            current = parent;
        }
    }
}

/// <summary>
/// Thread-safe, per-device isolated Owner multi-prototype voiceprint store (macOS PR #136):
/// <list type="bullet">
/// <item>Up to <c>K = 5</c> L2-normalized 192-d Owner prototypes per <see cref="AudioDeviceBucket"/>;</item>
/// <item>Session-scoped RAM-only anonymous <c>other_N</c> clusters (never persisted to disk);</item>
/// <item>Non-weakening hard safety floors (<c>&gt;= 1000 ms</c> reliable, <c>&gt;= 1500 ms</c> &amp; <c>&gt;= 15.0 dB</c> auto-enroll);</item>
/// <item>Bystander anti-poisoning consistency floor strictly <c>&gt; OwnerMediumThreshold</c> and <c>&gt;= max(OwnerHighThreshold, 0.55)</c>;</item>
/// <item>Monotonic <see cref="CurrentProfileGeneration"/> fencing on full and per-bucket clears;</item>
/// <item>Per-path serialized I/O committing atomic disk writes/deletes BEFORE publishing in-memory state, keeping <see cref="Score"/> completely lock-free of disk I/O.</item>
/// </list>
/// </summary>
public sealed class SpeakerProfileStore
{
    public const int CurrentSchemaVersion = 1;
    public const int DefaultMaxPrototypesPerDevice = 5;
    public const string DefaultEmbeddingSpaceId = SpeakerEmbeddingMath.EmbeddingSpaceId;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly object PathRegistryGate = new();
    private static readonly Dictionary<string, WeakReference<PathCoordinator>> PathCoordinators =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private enum StoreLoadStatus
    {
        Unloaded = 0,
        Missing = 1,
        Loaded = 2,
        Failed = 3
    }

    private sealed class SharedSpaceState
    {
        public required ISpeakerProfileFileStorage Storage { get; init; }
        public required string EmbeddingSpaceId { get; init; }
        public StoreLoadStatus LoadStatus { get; set; } = StoreLoadStatus.Unloaded;
        public ulong LoadedDiskRevision { get; set; }
        public bool RequiresDiskRevalidation { get; set; }
        public Dictionary<string, DeviceProfileState> Profiles { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed class PathCoordinator
    {
        public SerialWorkQueue IoQueue { get; } = new();
        public object StateLock { get; } = new();
        public ulong ProfileGeneration { get; set; }
        public ulong DiskRevision { get; set; }
        private readonly List<SharedSpaceState> _spaces = [];

        public SharedSpaceState GetOrCreateSpaceLocked(ISpeakerProfileFileStorage storage, string embeddingSpaceId)
        {
            for (int i = 0; i < _spaces.Count; i++)
            {
                SharedSpaceState s = _spaces[i];
                if (ReferenceEquals(s.Storage, storage) &&
                    string.Equals(s.EmbeddingSpaceId, embeddingSpaceId, StringComparison.Ordinal))
                {
                    return s;
                }
            }

            var created = new SharedSpaceState
            {
                Storage = storage,
                EmbeddingSpaceId = embeddingSpaceId
            };
            _spaces.Add(created);
            return created;
        }

        public void MarkAllSpacesRequireRevalidationLocked()
        {
            for (int i = 0; i < _spaces.Count; i++)
                _spaces[i].RequiresDiskRevalidation = true;
        }

        public void MarkOtherSpacesRequireRevalidationLocked(SharedSpaceState currentSpace)
        {
            for (int i = 0; i < _spaces.Count; i++)
            {
                if (!ReferenceEquals(_spaces[i], currentSpace))
                    _spaces[i].RequiresDiskRevalidation = true;
            }
        }

        public void MarkAllSpacesClearedLocked(ulong newDiskRevision)
        {
            for (int i = 0; i < _spaces.Count; i++)
            {
                SharedSpaceState s = _spaces[i];
                s.Profiles = new Dictionary<string, DeviceProfileState>(StringComparer.Ordinal);
                s.LoadStatus = StoreLoadStatus.Missing;
                s.LoadedDiskRevision = newDiskRevision;
                s.RequiresDiskRevalidation = false;
            }
        }
    }

    public sealed record Configuration
    {
        public const int HardFloorMinReliableVoicedMs = 1_000;
        public const int HardFloorAutoEnrollMinVoicedMs = 1_500;
        public const double HardFloorAutoEnrollMinSnrDb = 15.0;
        public const float DefaultAutoEnrollConsistencyFloor = 0.55f;
        public const float MaxOwnerMediumThreshold = SkydiveEnvConfig.MaxSpeakerOwnerMediumThreshold;
        public const int SlidingWindowCoverageRequiredMs = 2_000;
        public const int HardMaxPrototypesPerDevice = 64;

        private readonly int _maxPrototypesPerDevice = DefaultMaxPrototypesPerDevice;
        private readonly int _maxOtherClustersPerDevice = 16;

        public int MaxPrototypesPerDevice
        {
            get => _maxPrototypesPerDevice;
            init => _maxPrototypesPerDevice = Math.Clamp(value, 1, HardMaxPrototypesPerDevice);
        }
        public float OwnerHighThreshold { get; init; }
        public float OwnerMediumThreshold { get; init; }
        public float NonOwnerHighConfidenceUpperBound { get; init; }
        public int MinReliableVoicedMs { get; init; }
        public int AutoEnrollMinVoicedMs { get; init; }
        public double AutoEnrollMinSnrDb { get; init; }
        public float PrototypeMergeCosineThreshold { get; init; }
        public float AutoEnrollConsistencyThreshold { get; init; }
        public float OtherClusterCosineThreshold { get; init; }
        public int MaxOtherClustersPerDevice
        {
            get => _maxOtherClustersPerDevice;
            init => _maxOtherClustersPerDevice = Math.Max(1, value);
        }
        public string EmbeddingSpaceId { get; init; }

        public static Configuration Default { get; } = new();

        public Configuration(
            int maxPrototypesPerDevice = DefaultMaxPrototypesPerDevice,
            float ownerHighThreshold = SkydiveEnvConfig.DefaultSpeakerOwnerHighThreshold,
            float ownerMediumThreshold = SkydiveEnvConfig.DefaultSpeakerOwnerMediumThreshold,
            float nonOwnerHighConfidenceUpperBound = 0.35f,
            int minReliableVoicedMs = HardFloorMinReliableVoicedMs,
            int autoEnrollMinVoicedMs = HardFloorAutoEnrollMinVoicedMs,
            double autoEnrollMinSnrDb = HardFloorAutoEnrollMinSnrDb,
            float prototypeMergeCosineThreshold = 0.85f,
            float autoEnrollConsistencyThreshold = SkydiveEnvConfig.DefaultSpeakerOwnerHighThreshold,
            float otherClusterCosineThreshold = 0.55f,
            int maxOtherClustersPerDevice = 16,
            string embeddingSpaceId = DefaultEmbeddingSpaceId)
        {
            MaxPrototypesPerDevice = Math.Clamp(maxPrototypesPerDevice, 1, HardMaxPrototypesPerDevice);
            float safeHigh = float.IsFinite(ownerHighThreshold)
                ? Math.Clamp(ownerHighThreshold, 0.0f, 1.0f)
                : SkydiveEnvConfig.DefaultSpeakerOwnerHighThreshold;
            float safeMedium = float.IsFinite(ownerMediumThreshold)
                ? Math.Clamp(ownerMediumThreshold, 0.0f, MathF.Min(safeHigh, MaxOwnerMediumThreshold))
                : MathF.Min(MathF.Min(safeHigh, MaxOwnerMediumThreshold), SkydiveEnvConfig.DefaultSpeakerOwnerMediumThreshold);

            OwnerHighThreshold = safeHigh;
            OwnerMediumThreshold = safeMedium;

            float rawNonOwner = float.IsFinite(nonOwnerHighConfidenceUpperBound)
                ? nonOwnerHighConfidenceUpperBound
                : 0.35f;
            NonOwnerHighConfidenceUpperBound = ClampNonOwnerUpperBound(rawNonOwner, safeMedium);

            MinReliableVoicedMs = Math.Max(HardFloorMinReliableVoicedMs, minReliableVoicedMs);
            AutoEnrollMinVoicedMs = Math.Max(HardFloorAutoEnrollMinVoicedMs, autoEnrollMinVoicedMs);
            double safeSnr = double.IsFinite(autoEnrollMinSnrDb) ? autoEnrollMinSnrDb : HardFloorAutoEnrollMinSnrDb;
            AutoEnrollMinSnrDb = Math.Max(HardFloorAutoEnrollMinSnrDb, safeSnr);

            float safeMerge = float.IsFinite(prototypeMergeCosineThreshold) ? prototypeMergeCosineThreshold : 0.85f;
            PrototypeMergeCosineThreshold = Math.Clamp(safeMerge, 0.0f, 1.0f);

            float rawConsistency = float.IsFinite(autoEnrollConsistencyThreshold)
                ? autoEnrollConsistencyThreshold
                : safeHigh;
            AutoEnrollConsistencyThreshold = ClampConsistencyThreshold(rawConsistency, safeHigh, safeMedium);

            float safeOther = float.IsFinite(otherClusterCosineThreshold) ? otherClusterCosineThreshold : 0.55f;
            OtherClusterCosineThreshold = Math.Clamp(safeOther, -1.0f, 1.0f);
            MaxOtherClustersPerDevice = Math.Max(1, maxOtherClustersPerDevice);
            EmbeddingSpaceId = string.IsNullOrWhiteSpace(embeddingSpaceId)
                ? DefaultEmbeddingSpaceId
                : embeddingSpaceId.Trim();
        }

        internal static float ClampNonOwnerUpperBound(float candidate, float ownerMediumThreshold)
        {
            float strictCeiling = MathF.Max(-1.0f, MathF.BitDecrement(ownerMediumThreshold));
            return MathF.Min(strictCeiling, MathF.Max(-1.0f, candidate));
        }

        internal static float ClampConsistencyThreshold(
            float candidate,
            float ownerHighThreshold,
            float ownerMediumThreshold)
        {
            float strictlyAboveMedium = MathF.Min(1.0f, MathF.BitIncrement(ownerMediumThreshold));
            float minimumFloor = MathF.Min(
                1.0f,
                MathF.Max(strictlyAboveMedium, MathF.Max(ownerHighThreshold, DefaultAutoEnrollConsistencyFloor)));
            return MathF.Min(1.0f, MathF.Max(minimumFloor, candidate));
        }

        public static Configuration FromEnv(Func<string, string?>? envReader = null) =>
            new(
                ownerHighThreshold: SkydiveEnvConfig.ResolveSpeakerOwnerHighThreshold(envReader),
                ownerMediumThreshold: SkydiveEnvConfig.ResolveSpeakerOwnerMediumThreshold(envReader),
                autoEnrollMinSnrDb: SkydiveEnvConfig.ResolveSpeakerAutoEnrollMinSnrDb(envReader));
    }

    private sealed class DeviceProfileState
    {
        public required string BucketKey { get; init; }
        public required AudioDeviceBucket Bucket { get; init; }
        public required List<OwnerVoicePrototype> Prototypes { get; init; }

        public DeviceProfileState Clone() => new()
        {
            BucketKey = BucketKey,
            Bucket = Bucket,
            Prototypes = new List<OwnerVoicePrototype>(Prototypes)
        };
    }

    private sealed class SessionOtherCluster
    {
        public required int Id { get; init; }
        public required float[] Centroid { get; set; }
        public int SampleCount { get; set; }
        public double UpdatedAtUnixSeconds { get; set; }
    }

    private sealed class PersistedPayloadDto
    {
        [JsonPropertyName("schemaVersion")]
        public int SchemaVersion { get; set; }

        [JsonPropertyName("embeddingSpaceId")]
        public string? EmbeddingSpaceId { get; set; }

        [JsonPropertyName("updatedAt")]
        public double UpdatedAt { get; set; }

        [JsonPropertyName("deviceBuckets")]
        public Dictionary<string, PersistedDeviceProfileDto>? DeviceBuckets { get; set; }
    }

    private sealed class PersistedDeviceProfileDto
    {
        [JsonPropertyName("bucketKey")]
        public string? BucketKey { get; set; }

        [JsonPropertyName("prototypes")]
        public List<PersistedPrototypeDto>? Prototypes { get; set; }
    }

    private sealed class PersistedPrototypeDto
    {
        [JsonPropertyName("embedding")]
        public float[]? Embedding { get; set; }

        [JsonPropertyName("sampleCount")]
        public int SampleCount { get; set; }

        [JsonPropertyName("qualityScore")]
        public float QualityScore { get; set; }

        [JsonPropertyName("updatedAt")]
        public double UpdatedAt { get; set; }
    }

    private readonly PathCoordinator _coordinator;
    private readonly SharedSpaceState _space;
    private readonly ISpeakerProfileFileStorage _storage;
    private readonly object _clusterLock = new();

    private readonly Dictionary<string, List<SessionOtherCluster>> _otherClustersByBucket = new(StringComparer.Ordinal);
    private int _nextOtherClusterId = 1;
    private ulong _instanceGeneration;
    private bool _localLoadFailed;

    public SpeakerProfileStore(
        string? storagePath = null,
        Configuration? configuration = null,
        bool loadFromDisk = true,
        ISpeakerProfileFileStorage? storage = null)
    {
        StoragePath = Path.GetFullPath(string.IsNullOrWhiteSpace(storagePath) ? GetDefaultStoragePath() : storagePath);
        Config = configuration ?? Configuration.Default;
        _storage = storage ?? DefaultAtomicSpeakerProfileFileStorage.Instance;
        _coordinator = GetOrCreateCoordinatorForPath(StoragePath);
        lock (_coordinator.StateLock)
        {
            _space = _coordinator.GetOrCreateSpaceLocked(_storage, Config.EmbeddingSpaceId);
            _instanceGeneration = _coordinator.ProfileGeneration;
        }

        if (loadFromDisk)
            LoadPersistedProfilesIfPresent();
    }

    public string StoragePath { get; }
    public Configuration Config { get; }

    /// <summary>True when this instance's most recent disk load failed (locked, corrupt, untrusted ACL, or incompatible schema/embedding space).</summary>
    public bool HasLoadFailure
    {
        get
        {
            lock (_coordinator.StateLock)
                return _localLoadFailed;
        }
    }

    public ulong CurrentProfileGeneration
    {
        get
        {
            lock (_coordinator.StateLock)
                return _coordinator.ProfileGeneration;
        }
    }

    public static string GetDefaultStoragePath(string? localAppDataDir = null)
    {
        string root = string.IsNullOrWhiteSpace(localAppDataDir)
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : localAppDataDir;
        return Path.Combine(root, "CopilotSkydive", "speaker-profiles.json");
    }

    private bool IsSnapshotFreshAndReadableLocked() =>
        !_localLoadFailed &&
        _space.LoadStatus != StoreLoadStatus.Failed &&
        _space.LoadedDiskRevision == _coordinator.DiskRevision;

    /// <summary>
    /// Zero-allocation fast check returning whether at least one Owner prototype is enrolled on any
    /// non-unknown device bucket (aligned with macOS PR #190 <c>SpeakerProfileStore.hasAnyPrototypes</c>).
    /// </summary>
    public bool HasAnyPrototypes
    {
        get
        {
            lock (_coordinator.StateLock)
            {
                if (!IsSnapshotFreshAndReadableLocked())
                    return false;
                foreach (DeviceProfileState state in _space.Profiles.Values)
                {
                    if (!state.Bucket.IsUnknown && state.Prototypes.Count > 0)
                        return true;
                }
                return false;
            }
        }
    }

    public bool IsCalibrated(AudioDeviceBucket deviceBucket)
    {
        if (deviceBucket.IsUnknown)
            return false;
        lock (_coordinator.StateLock)
            return IsSnapshotFreshAndReadableLocked() &&
                   _space.Profiles.TryGetValue(deviceBucket.BucketKey, out DeviceProfileState? state) &&
                   state.Prototypes.Count > 0;
    }

    public IReadOnlyList<OwnerVoicePrototype> GetOwnerPrototypes(AudioDeviceBucket deviceBucket)
    {
        if (deviceBucket.IsUnknown)
            return [];
        lock (_coordinator.StateLock)
        {
            if (!IsSnapshotFreshAndReadableLocked() ||
                !_space.Profiles.TryGetValue(deviceBucket.BucketKey, out DeviceProfileState? state) ||
                state.Prototypes.Count == 0)
            {
                return [];
            }
            var copy = new OwnerVoicePrototype[state.Prototypes.Count];
            for (int i = 0; i < state.Prototypes.Count; i++)
            {
                OwnerVoicePrototype p = state.Prototypes[i];
                copy[i] = new OwnerVoicePrototype(p.Embedding, p.SampleCount, p.QualityScore, p.UpdatedAtUnixSeconds);
            }
            return copy;
        }
    }

    public IReadOnlyList<AudioDeviceBucket> GetCalibratedDeviceBuckets()
    {
        lock (_coordinator.StateLock)
        {
            if (!IsSnapshotFreshAndReadableLocked())
                return [];
            var list = new List<AudioDeviceBucket>();
            foreach (DeviceProfileState state in _space.Profiles.Values)
            {
                if (!state.Bucket.IsUnknown && state.Prototypes.Count > 0)
                    list.Add(state.Bucket);
            }
            return list;
        }
    }

    public int GetSessionOtherClusterCount(AudioDeviceBucket deviceBucket)
    {
        lock (_clusterLock)
        {
            return _otherClustersByBucket.TryGetValue(deviceBucket.BucketKey, out List<SessionOtherCluster>? list)
                ? list.Count
                : 0;
        }
    }

    /// <summary>
    /// Evaluates a wake-confirmed candidate utterance for zero-wizard silent Owner enrollment.
    /// Enforces all non-weakening safety floors, fail-closed coverage for <c>&gt;= 2000 ms</c>,
    /// bystander anti-poisoning consistency floor, <paramref name="expectedGeneration"/> fencing,
    /// reload-before-mutate safety on prior load failures, and commits atomically to disk BEFORE publishing memory.
    /// </summary>
    public bool RecordAutoEnrollmentCandidate(
        ReadOnlySpan<float> embedding,
        AudioDeviceBucket deviceBucket,
        int voicedMs,
        double snrDb,
        bool isWakeConfirmed,
        bool isMixedSpeaker = false,
        bool? hasCompleteWindowCoverage = null,
        ulong? expectedGeneration = null)
    {
        int minVoicedMs = Math.Max(Configuration.HardFloorAutoEnrollMinVoicedMs, Config.AutoEnrollMinVoicedMs);
        double minSnrDb = Math.Max(
            Configuration.HardFloorAutoEnrollMinSnrDb,
            double.IsFinite(Config.AutoEnrollMinSnrDb) ? Config.AutoEnrollMinSnrDb : Configuration.HardFloorAutoEnrollMinSnrDb);
        bool effectiveCompleteCoverage = hasCompleteWindowCoverage ?? (voicedMs < Configuration.SlidingWindowCoverageRequiredMs);

        if (deviceBucket.IsUnknown ||
            !isWakeConfirmed ||
            isMixedSpeaker ||
            !effectiveCompleteCoverage ||
            voicedMs < minVoicedMs ||
            !double.IsFinite(snrDb) ||
            snrDb < minSnrDb ||
            embedding.Length != SpeakerEmbeddingMath.EmbeddingDimension)
        {
            return false;
        }

        float[]? normalized = SpeakerEmbeddingMath.L2Normalize(embedding);
        if (normalized is null)
            return false;

        float quality = ComputeQualityScore(voicedMs, snrDb);
        (float safeOwnerHigh, float safeOwnerMedium, _, float consistencyFloor) = ResolveEffectiveThresholds();

        return _coordinator.IoQueue.RunSync(() =>
        {
            if (!EnsureAuthoritativeSnapshotReadyOnIoQueue(out ulong currentGen, out Dictionary<string, DeviceProfileState> snapshot))
                return false;

            if (expectedGeneration.HasValue && currentGen != expectedGeneration.Value)
                return false;

            string key = deviceBucket.BucketKey;
            if (snapshot.TryGetValue(key, out DeviceProfileState? existing) && existing.Prototypes.Count > 0)
            {
                float bestExistingSim = MaxSimilarity(normalized, existing.Prototypes);
                if (bestExistingSim < consistencyFloor || bestExistingSim <= safeOwnerMedium)
                    return false;
            }

            UpsertOwnerPrototype(snapshot, normalized, deviceBucket, quality, Config);

            try
            {
                PersistPayload(snapshot);
            }
            catch
            {
                return false;
            }

            lock (_coordinator.StateLock)
            {
                _coordinator.DiskRevision++;
                _space.Profiles = snapshot;
                _space.LoadStatus = StoreLoadStatus.Loaded;
                _space.LoadedDiskRevision = _coordinator.DiskRevision;
                _instanceGeneration = _coordinator.ProfileGeneration;
                _localLoadFailed = false;
            }
            return true;
        });
    }

    /// <summary>
    /// Consumes a <see cref="SpeakerWindowAnalysis"/> directly so omitted/inflated VAD duration or partial
    /// sliding-window coverage can never bypass enrollment safety gates.
    /// </summary>
    public bool RecordAutoEnrollmentCandidate(
        SpeakerWindowAnalysis analysis,
        AudioDeviceBucket deviceBucket,
        double snrDb,
        bool isWakeConfirmed,
        ulong? expectedGeneration = null)
    {
        ArgumentNullException.ThrowIfNull(analysis);
        if (!analysis.HasVerifiedVoicedDuration ||
            analysis.VoicedDurationMs > analysis.AudioDurationMs ||
            analysis.WindowCount <= 0 ||
            analysis.WindowCount != analysis.ExpectedWindowCount)
        {
            return false;
        }

        return RecordAutoEnrollmentCandidate(
            embedding: analysis.PrimaryEmbeddingSpan,
            deviceBucket: deviceBucket,
            voicedMs: analysis.VoicedDurationMs,
            snrDb: snrDb,
            isWakeConfirmed: isWakeConfirmed,
            isMixedSpeaker: analysis.IsMixedSpeaker,
            hasCompleteWindowCoverage: analysis.HasCompleteWindowCoverage,
            expectedGeneration: expectedGeneration);
    }

    /// <summary>
    /// Explicitly enrolls a verified Owner prototype into <paramref name="deviceBucket"/>,
    /// refusing destructive overwrite while the on-disk file is unreadable and committing atomically before memory.
    /// </summary>
    public bool EnrollOwnerPrototype(
        ReadOnlySpan<float> embedding,
        AudioDeviceBucket deviceBucket,
        float qualityScore = 1.0f)
    {
        if (deviceBucket.IsUnknown || embedding.Length != SpeakerEmbeddingMath.EmbeddingDimension)
            return false;

        float[]? normalized = SpeakerEmbeddingMath.L2Normalize(embedding);
        if (normalized is null)
            return false;

        float clampedQuality = float.IsFinite(qualityScore) ? Math.Clamp(qualityScore, 0.0f, 1.0f) : 1.0f;

        return _coordinator.IoQueue.RunSync(() =>
        {
            if (!EnsureAuthoritativeSnapshotReadyOnIoQueue(out _, out Dictionary<string, DeviceProfileState> updated))
                return false;

            UpsertOwnerPrototype(updated, normalized, deviceBucket, clampedQuality, Config);

            try
            {
                PersistPayload(updated);
            }
            catch
            {
                return false;
            }

            lock (_coordinator.StateLock)
            {
                _coordinator.DiskRevision++;
                _space.Profiles = updated;
                _space.LoadStatus = StoreLoadStatus.Loaded;
                _space.LoadedDiskRevision = _coordinator.DiskRevision;
                _instanceGeneration = _coordinator.ProfileGeneration;
                _localLoadFailed = false;
            }
            return true;
        });
    }

    /// <summary>
    /// Soft-scores an utterance embedding against Owner prototypes enrolled for <paramref name="deviceBucket"/>.
    /// NEVER performs disk I/O and NEVER waits on the serial I/O queue.
    /// </summary>
    public SpeakerMatchResult Score(
        ReadOnlySpan<float> embedding,
        AudioDeviceBucket deviceBucket,
        int voicedMs,
        AcousticProximityMetrics? proximity = null,
        bool overlapDetected = false,
        bool? hasCompleteWindowCoverage = null)
    {
        AcousticProximityMetrics resolvedProximity = proximity ?? AcousticProximityMetrics.Unknown;
        int sanitizedVoicedMs = Math.Max(0, voicedMs);
        string key = deviceBucket.BucketKey;

        IReadOnlyList<OwnerVoicePrototype>? prototypes;
        ulong observedGen;
        ulong observedRev;
        lock (_coordinator.StateLock)
        {
            observedGen = _coordinator.ProfileGeneration;
            observedRev = _coordinator.DiskRevision;
            prototypes = IsSnapshotFreshAndReadableLocked() &&
                         !deviceBucket.IsUnknown &&
                         _space.Profiles.TryGetValue(key, out DeviceProfileState? state)
                ? state.Prototypes
                : null;
        }

        bool isCalibrated = prototypes is not null && prototypes.Count > 0;
        if (!isCalibrated)
        {
            return new SpeakerMatchResult(
                SpeakerLabel.Unknown,
                0.0f,
                SpeakerMatchConfidence.Low,
                IsCalibratedForDevice: false,
                sanitizedVoicedMs,
                deviceBucket,
                resolvedProximity,
                overlapDetected);
        }

        float[]? normalized = embedding.Length == SpeakerEmbeddingMath.EmbeddingDimension
            ? SpeakerEmbeddingMath.L2Normalize(embedding)
            : null;
        if (normalized is null)
        {
            return new SpeakerMatchResult(
                SpeakerLabel.Unknown,
                0.0f,
                SpeakerMatchConfidence.Low,
                IsCalibratedForDevice: true,
                sanitizedVoicedMs,
                deviceBucket,
                resolvedProximity,
                overlapDetected);
        }

        float ownerSimilarity = MaxSimilarity(normalized, prototypes!);
        int effectiveMinReliableMs = Math.Max(Configuration.HardFloorMinReliableVoicedMs, Config.MinReliableVoicedMs);
        bool isReliableDuration = sanitizedVoicedMs >= effectiveMinReliableMs;
        bool effectiveCompleteCoverage = hasCompleteWindowCoverage ?? (sanitizedVoicedMs < Configuration.SlidingWindowCoverageRequiredMs);
        bool safetyForcesLowConfidence = !isReliableDuration || overlapDetected || !effectiveCompleteCoverage;

        (float ownerHigh, float ownerMedium, float nonOwnerUpper, _) = ResolveEffectiveThresholds();

        SpeakerLabel label;
        SpeakerMatchConfidence rawConfidence;

        if (ownerSimilarity >= ownerHigh)
        {
            label = SpeakerLabel.Owner;
            rawConfidence = SpeakerMatchConfidence.High;
        }
        else if (ownerSimilarity >= ownerMedium)
        {
            label = SpeakerLabel.Owner;
            rawConfidence = SpeakerMatchConfidence.Medium;
        }
        else if (ownerSimilarity <= nonOwnerUpper && ownerSimilarity < ownerMedium)
        {
            if (!safetyForcesLowConfidence)
            {
                // Fixed lock order: _coordinator.StateLock -> _clusterLock. Re-verify generation/revision
                // so a concurrent ClearAllProfiles/ClearProfiles cannot have a stale Score() resurrect other_N.
                int? clusterId = null;
                lock (_coordinator.StateLock)
                {
                    if (_coordinator.ProfileGeneration == observedGen &&
                        _coordinator.DiskRevision == observedRev &&
                        IsSnapshotFreshAndReadableLocked() &&
                        _space.Profiles.ContainsKey(key))
                    {
                        lock (_clusterLock)
                            clusterId = AssignOrUpdateOtherClusterLocked(normalized, key);
                    }
                }

                if (clusterId.HasValue)
                {
                    label = SpeakerLabel.Other(clusterId.Value);
                    rawConfidence = SpeakerMatchConfidence.High;
                }
                else
                {
                    return new SpeakerMatchResult(
                        SpeakerLabel.Unknown,
                        0.0f,
                        SpeakerMatchConfidence.Low,
                        IsCalibratedForDevice: false,
                        sanitizedVoicedMs,
                        deviceBucket,
                        resolvedProximity,
                        overlapDetected);
                }
            }
            else
            {
                label = SpeakerLabel.Unknown;
                rawConfidence = SpeakerMatchConfidence.Low;
            }
        }
        else
        {
            label = SpeakerLabel.Unknown;
            rawConfidence = SpeakerMatchConfidence.Low;
        }

        SpeakerMatchConfidence finalConfidence = safetyForcesLowConfidence
            ? SpeakerMatchConfidence.Low
            : rawConfidence;

        return new SpeakerMatchResult(
            label,
            ownerSimilarity,
            finalConfidence,
            IsCalibratedForDevice: true,
            sanitizedVoicedMs,
            deviceBucket,
            resolvedProximity,
            overlapDetected);
    }

    public SpeakerMatchResult Score(
        SpeakerWindowAnalysis analysis,
        AudioDeviceBucket deviceBucket,
        AcousticProximityMetrics? proximity = null)
    {
        ArgumentNullException.ThrowIfNull(analysis);
        bool validDuration = analysis.HasVerifiedVoicedDuration && analysis.VoicedDurationMs <= analysis.AudioDurationMs;
        bool completeCoverage = analysis.HasCompleteWindowCoverage &&
                                analysis.WindowCount > 0 &&
                                analysis.WindowCount == analysis.ExpectedWindowCount;
        return Score(
            embedding: analysis.PrimaryEmbeddingSpan,
            deviceBucket: deviceBucket,
            voicedMs: validDuration ? analysis.VoicedDurationMs : 0,
            proximity: proximity,
            overlapDetected: analysis.OverlapDetected,
            hasCompleteWindowCoverage: completeCoverage);
    }

    /// <summary>Clears strictly RAM-only session anonymous <c>other_N</c> clusters while preserving Owner prototypes.</summary>
    public void ResetSessionClusters()
    {
        lock (_clusterLock)
        {
            _otherClustersByBucket.Clear();
            _nextOtherClusterId = 1;
        }
    }

    /// <summary>
    /// Synchronously bumps shared <see cref="CurrentProfileGeneration"/> and deletes persisted voiceprints on disk FIRST,
    /// clearing shared in-memory Owner prototypes and session clusters ONLY if disk deletion succeeds.
    /// </summary>
    public bool ClearAllProfiles()
    {
        lock (_coordinator.StateLock)
        {
            _coordinator.ProfileGeneration++;
            _instanceGeneration = _coordinator.ProfileGeneration;
        }
        return _coordinator.IoQueue.RunSync(PerformClearAllOnIoQueue);
    }

    /// <summary>
    /// Non-blocking off-UI-thread variant of <see cref="ClearAllProfiles"/>; bumps shared <see cref="CurrentProfileGeneration"/>
    /// synchronously at invocation time so queued pre-clear auto-enrollment candidates cannot resurrect deleted profiles.
    /// </summary>
    public Task<bool> ClearAllProfilesAsync(CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return Task.FromCanceled<bool>(ct);
        lock (_coordinator.StateLock)
        {
            _coordinator.ProfileGeneration++;
            _instanceGeneration = _coordinator.ProfileGeneration;
        }
        return _coordinator.IoQueue.EnqueueAsync(PerformClearAllOnIoQueue, CancellationToken.None);
    }

    /// <summary>
    /// Removes Owner prototypes and session clusters for a single <paramref name="deviceBucket"/>,
    /// bumping shared <see cref="CurrentProfileGeneration"/> synchronously, refusing destructive delete on prior load failure,
    /// and committing disk update/delete BEFORE memory.
    /// </summary>
    public bool ClearProfiles(AudioDeviceBucket deviceBucket)
    {
        lock (_coordinator.StateLock)
        {
            _coordinator.ProfileGeneration++;
            _instanceGeneration = _coordinator.ProfileGeneration;
        }

        return _coordinator.IoQueue.RunSync(() =>
        {
            if (!EnsureAuthoritativeSnapshotReadyOnIoQueue(out _, out Dictionary<string, DeviceProfileState> updated))
                return false;

            string key = deviceBucket.BucketKey;
            updated.Remove(key);

            try
            {
                if (updated.Count == 0)
                    _storage.DeleteIfExists(StoragePath);
                else
                    PersistPayload(updated);
            }
            catch
            {
                return false;
            }

            lock (_coordinator.StateLock)
            {
                _coordinator.DiskRevision++;
                _space.Profiles = updated;
                _space.LoadStatus = updated.Count == 0 ? StoreLoadStatus.Missing : StoreLoadStatus.Loaded;
                _space.LoadedDiskRevision = _coordinator.DiskRevision;
                _localLoadFailed = false;
                lock (_clusterLock)
                {
                    _otherClustersByBucket.Remove(key);
                }
            }
            return true;
        });
    }

    /// <summary>
    /// Explicitly flushes authoritative Owner prototypes atomically to disk without holding state locks.
    /// Rejects stale saves when a prior load failed or another instance on the same path cleared profiles.
    /// </summary>
    public void Save()
    {
        _coordinator.IoQueue.RunSync(() =>
        {
            if (!EnsureAuthoritativeSnapshotReadyOnIoQueue(out ulong currentGen, out Dictionary<string, DeviceProfileState> snapshot))
                throw new InvalidOperationException("Cannot save speaker profiles while the existing storage file failed to load.");

            if (currentGen != _instanceGeneration)
                throw new InvalidOperationException("Refusing stale Save() after speaker profiles were cleared on this path.");

            PersistPayload(snapshot);
            lock (_coordinator.StateLock)
            {
                _coordinator.DiskRevision++;
                _space.Profiles = snapshot;
                _space.LoadStatus = StoreLoadStatus.Loaded;
                _space.LoadedDiskRevision = _coordinator.DiskRevision;
                _localLoadFailed = false;
            }
            return true;
        });
    }

    private bool PerformClearAllOnIoQueue()
    {
        try
        {
            _storage.DeleteIfExists(StoragePath);
        }
        catch
        {
            return false;
        }

        lock (_coordinator.StateLock)
        {
            _coordinator.DiskRevision++;
            _coordinator.MarkAllSpacesClearedLocked(_coordinator.DiskRevision);
            _localLoadFailed = false;
            lock (_clusterLock)
            {
                _otherClustersByBucket.Clear();
                _nextOtherClusterId = 1;
            }
        }
        return true;
    }

    private bool EnsureAuthoritativeSnapshotReadyOnIoQueue(
        out ulong currentGeneration,
        out Dictionary<string, DeviceProfileState> snapshot)
    {
        bool needsReload;
        lock (_coordinator.StateLock)
        {
            needsReload = _localLoadFailed ||
                          _space.RequiresDiskRevalidation ||
                          _space.LoadStatus is StoreLoadStatus.Unloaded or StoreLoadStatus.Failed ||
                          _space.LoadedDiskRevision != _coordinator.DiskRevision;
        }

        if (needsReload)
            TryLoadFromDiskOnIoQueue();

        lock (_coordinator.StateLock)
        {
            currentGeneration = _coordinator.ProfileGeneration;
            if (_localLoadFailed || _space.LoadStatus is StoreLoadStatus.Unloaded or StoreLoadStatus.Failed)
            {
                snapshot = new Dictionary<string, DeviceProfileState>(StringComparer.Ordinal);
                return false;
            }
            snapshot = CloneProfiles(_space.Profiles);
            return true;
        }
    }

    private (float OwnerHigh, float OwnerMedium, float NonOwnerUpper, float ConsistencyFloor) ResolveEffectiveThresholds()
    {
        float safeHigh = float.IsFinite(Config.OwnerHighThreshold)
            ? Math.Clamp(Config.OwnerHighThreshold, 0.0f, 1.0f)
            : SkydiveEnvConfig.DefaultSpeakerOwnerHighThreshold;
        float safeMedium = float.IsFinite(Config.OwnerMediumThreshold)
            ? Math.Clamp(Config.OwnerMediumThreshold, 0.0f, MathF.Min(safeHigh, Configuration.MaxOwnerMediumThreshold))
            : MathF.Min(MathF.Min(safeHigh, Configuration.MaxOwnerMediumThreshold), SkydiveEnvConfig.DefaultSpeakerOwnerMediumThreshold);
        float rawNonOwner = float.IsFinite(Config.NonOwnerHighConfidenceUpperBound)
            ? Config.NonOwnerHighConfidenceUpperBound
            : 0.35f;
        float nonOwnerUpper = Configuration.ClampNonOwnerUpperBound(rawNonOwner, safeMedium);
        float rawConsistency = float.IsFinite(Config.AutoEnrollConsistencyThreshold)
            ? Config.AutoEnrollConsistencyThreshold
            : safeHigh;
        float consistencyFloor = Configuration.ClampConsistencyThreshold(rawConsistency, safeHigh, safeMedium);
        return (safeHigh, safeMedium, nonOwnerUpper, consistencyFloor);
    }

    private void LoadPersistedProfilesIfPresent()
    {
        _coordinator.IoQueue.RunSync(TryLoadFromDiskOnIoQueue);
    }

    private bool TryLoadFromDiskOnIoQueue()
    {
        byte[]? rawBytes;
        try
        {
            rawBytes = _storage.ReadAllBytesIfExists(StoragePath);
        }
        catch
        {
            // Keep read-only snapshot intact for healthy running instances while requiring each space
            // on this path to revalidate disk before performing a future mutation.
            lock (_coordinator.StateLock)
            {
                _localLoadFailed = true;
                _coordinator.MarkAllSpacesRequireRevalidationLocked();
            }
            return false;
        }

        if (rawBytes is null)
        {
            lock (_coordinator.StateLock)
            {
                _space.Profiles = new Dictionary<string, DeviceProfileState>(StringComparer.Ordinal);
                _space.LoadStatus = StoreLoadStatus.Missing;
                _space.LoadedDiskRevision = _coordinator.DiskRevision;
                _space.RequiresDiskRevalidation = false;
                _coordinator.MarkOtherSpacesRequireRevalidationLocked(_space);
                _localLoadFailed = false;
            }
            return true;
        }

        if (rawBytes.Length == 0)
        {
            lock (_coordinator.StateLock)
            {
                _localLoadFailed = true;
                _coordinator.MarkAllSpacesRequireRevalidationLocked();
            }
            return false;
        }

        PersistedPayloadDto? payload;
        try
        {
            payload = JsonSerializer.Deserialize<PersistedPayloadDto>(rawBytes, SerializerOptions);
        }
        catch
        {
            lock (_coordinator.StateLock)
            {
                _localLoadFailed = true;
                _coordinator.MarkAllSpacesRequireRevalidationLocked();
            }
            return false;
        }

        if (payload is null ||
            payload.SchemaVersion != CurrentSchemaVersion ||
            !string.Equals(payload.EmbeddingSpaceId, Config.EmbeddingSpaceId, StringComparison.Ordinal) ||
            payload.DeviceBuckets is null)
        {
            lock (_coordinator.StateLock)
            {
                _localLoadFailed = true;
                _coordinator.MarkAllSpacesRequireRevalidationLocked();
            }
            return false;
        }

        // Load ALL valid persisted prototypes up to the unified read/write ceiling (HardMaxPrototypesPerDevice).
        // If an external file exceeds the ceiling, fail closed rather than silently truncating prototypes on Save().
        const int authoritativeMaxLoadedPrototypes = Configuration.HardMaxPrototypesPerDevice;
        var validated = new Dictionary<string, DeviceProfileState>(StringComparer.Ordinal);
        foreach ((string key, PersistedDeviceProfileDto? profile) in payload.DeviceBuckets)
        {
            if (profile is null ||
                !AudioDeviceBucket.TryParseBucketKey(profile.BucketKey ?? key, out AudioDeviceBucket bucket) ||
                bucket.IsUnknown ||
                !string.Equals(bucket.BucketKey, key, StringComparison.Ordinal) ||
                profile.Prototypes is null)
            {
                continue;
            }

            var validProtos = new List<OwnerVoicePrototype>(Math.Min(profile.Prototypes.Count, authoritativeMaxLoadedPrototypes));
            for (int i = 0; i < profile.Prototypes.Count; i++)
            {
                PersistedPrototypeDto? dto = profile.Prototypes[i];
                if (dto?.Embedding is null ||
                    dto.Embedding.Length != SpeakerEmbeddingMath.EmbeddingDimension)
                {
                    continue;
                }

                float[]? normalized = SpeakerEmbeddingMath.L2Normalize(dto.Embedding);
                if (normalized is null)
                    continue;

                if (validProtos.Count >= authoritativeMaxLoadedPrototypes)
                {
                    lock (_coordinator.StateLock)
                    {
                        _localLoadFailed = true;
                        _coordinator.MarkAllSpacesRequireRevalidationLocked();
                    }
                    return false;
                }

                validProtos.Add(new OwnerVoicePrototype(
                    normalized,
                    dto.SampleCount,
                    dto.QualityScore,
                    double.IsFinite(dto.UpdatedAt) ? dto.UpdatedAt : null));
            }

            if (validProtos.Count > 0)
            {
                validated[key] = new DeviceProfileState
                {
                    BucketKey = key,
                    Bucket = bucket,
                    Prototypes = validProtos
                };
            }
        }

        lock (_coordinator.StateLock)
        {
            _space.Profiles = validated;
            _space.LoadStatus = StoreLoadStatus.Loaded;
            _space.LoadedDiskRevision = _coordinator.DiskRevision;
            _space.RequiresDiskRevalidation = false;
            _coordinator.MarkOtherSpacesRequireRevalidationLocked(_space);
            _instanceGeneration = _coordinator.ProfileGeneration;
            _localLoadFailed = false;
        }
        return true;
    }

    private void PersistPayload(Dictionary<string, DeviceProfileState> profiles)
    {
        var dtoBuckets = new Dictionary<string, PersistedDeviceProfileDto>(profiles.Count, StringComparer.Ordinal);
        foreach ((string key, DeviceProfileState state) in profiles.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            if (state.Bucket.IsUnknown || state.Prototypes.Count == 0)
                continue;

            var protoDtos = new List<PersistedPrototypeDto>(state.Prototypes.Count);
            for (int i = 0; i < state.Prototypes.Count; i++)
            {
                OwnerVoicePrototype p = state.Prototypes[i];
                protoDtos.Add(new PersistedPrototypeDto
                {
                    Embedding = p.Embedding,
                    SampleCount = p.SampleCount,
                    QualityScore = p.QualityScore,
                    UpdatedAt = p.UpdatedAtUnixSeconds
                });
            }

            dtoBuckets[key] = new PersistedDeviceProfileDto
            {
                BucketKey = state.Bucket.BucketKey,
                Prototypes = protoDtos
            };
        }

        var payload = new PersistedPayloadDto
        {
            SchemaVersion = CurrentSchemaVersion,
            EmbeddingSpaceId = Config.EmbeddingSpaceId,
            UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
            DeviceBuckets = dtoBuckets
        };

        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload, SerializerOptions);
        _storage.WriteAtomicPrivate(StoragePath, bytes);
    }

    private static void UpsertOwnerPrototype(
        Dictionary<string, DeviceProfileState> profiles,
        float[] normalizedEmbedding,
        AudioDeviceBucket deviceBucket,
        float qualityScore,
        Configuration config)
    {
        double now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        int maxPrototypes = Math.Clamp(config.MaxPrototypesPerDevice, 1, Configuration.HardMaxPrototypesPerDevice);
        string key = deviceBucket.BucketKey;
        if (!profiles.TryGetValue(key, out DeviceProfileState? profile))
        {
            profile = new DeviceProfileState
            {
                BucketKey = key,
                Bucket = deviceBucket,
                Prototypes = []
            };
            profiles[key] = profile;
        }

        int bestIdx = -1;
        float bestSim = -1.0f;
        for (int i = 0; i < profile.Prototypes.Count; i++)
        {
            float sim = SpeakerEmbeddingMath.CosineSimilarity(normalizedEmbedding, profile.Prototypes[i].EmbeddingSpan);
            if (sim > bestSim)
            {
                bestSim = sim;
                bestIdx = i;
            }
        }

        if (bestIdx >= 0 && bestSim >= config.PrototypeMergeCosineThreshold)
        {
            profile.Prototypes[bestIdx] = EmaUpdatedPrototype(profile.Prototypes[bestIdx], normalizedEmbedding, qualityScore, now);
        }
        else if (profile.Prototypes.Count < maxPrototypes)
        {
            profile.Prototypes.Add(new OwnerVoicePrototype(normalizedEmbedding, 1, qualityScore, now));
        }
        else
        {
            int replaceIdx = SelectReplacementIndex(profile.Prototypes);
            profile.Prototypes[replaceIdx] = new OwnerVoicePrototype(normalizedEmbedding, 1, qualityScore, now);
        }
    }

    private int AssignOrUpdateOtherClusterLocked(float[] normalizedEmbedding, string bucketKey)
    {
        double now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        int maxClusters = Math.Max(1, Config.MaxOtherClustersPerDevice);
        if (!_otherClustersByBucket.TryGetValue(bucketKey, out List<SessionOtherCluster>? clusters))
        {
            clusters = [];
            _otherClustersByBucket[bucketKey] = clusters;
        }

        int bestIdx = -1;
        float bestSim = -1.0f;
        for (int i = 0; i < clusters.Count; i++)
        {
            float sim = SpeakerEmbeddingMath.CosineSimilarity(normalizedEmbedding, clusters[i].Centroid);
            if (sim > bestSim)
            {
                bestSim = sim;
                bestIdx = i;
            }
        }

        if (bestIdx >= 0 && bestSim >= Config.OtherClusterCosineThreshold)
        {
            SessionOtherCluster existing = clusters[bestIdx];
            const float alpha = 0.25f;
            var blended = new float[existing.Centroid.Length];
            for (int i = 0; i < blended.Length; i++)
                blended[i] = (1.0f - alpha) * existing.Centroid[i] + alpha * normalizedEmbedding[i];
            existing.Centroid = SpeakerEmbeddingMath.L2Normalize(blended) ?? existing.Centroid;
            existing.SampleCount++;
            existing.UpdatedAtUnixSeconds = now;
            return existing.Id;
        }

        int newId = _nextOtherClusterId++;
        if (clusters.Count >= maxClusters)
        {
            int oldestIdx = 0;
            for (int i = 1; i < clusters.Count; i++)
            {
                if (clusters[i].UpdatedAtUnixSeconds < clusters[oldestIdx].UpdatedAtUnixSeconds)
                    oldestIdx = i;
            }
            clusters.RemoveAt(oldestIdx);
        }

        clusters.Add(new SessionOtherCluster
        {
            Id = newId,
            Centroid = (float[])normalizedEmbedding.Clone(),
            SampleCount = 1,
            UpdatedAtUnixSeconds = now
        });
        return newId;
    }

    private static OwnerVoicePrototype EmaUpdatedPrototype(
        OwnerVoicePrototype existing,
        float[] incoming,
        float incomingQuality,
        double now)
    {
        float supportDampening = (float)(1.0 / Math.Sqrt(Math.Min(existing.SampleCount, 16)));
        float rawAlpha = (0.15f + 0.20f * incomingQuality) * MathF.Max(0.5f, supportDampening);
        float alpha = Math.Clamp(rawAlpha, 0.10f, 0.35f);

        ReadOnlySpan<float> existingSpan = existing.EmbeddingSpan;
        var blended = new float[existingSpan.Length];
        for (int i = 0; i < blended.Length; i++)
            blended[i] = (1.0f - alpha) * existingSpan[i] + alpha * incoming[i];

        float[] normalized = SpeakerEmbeddingMath.L2Normalize(blended) ?? existing.Embedding;
        float updatedQuality = Math.Clamp(
            MathF.Max(existing.QualityScore, (1.0f - alpha) * existing.QualityScore + alpha * incomingQuality),
            0.0f,
            1.0f);

        return new OwnerVoicePrototype(normalized, existing.SampleCount + 1, updatedQuality, now);
    }

    private static int SelectReplacementIndex(List<OwnerVoicePrototype> prototypes)
    {
        int weakestIdx = 0;
        double weakestRank = double.MaxValue;
        double weakestTime = double.MaxValue;

        for (int i = 0; i < prototypes.Count; i++)
        {
            OwnerVoicePrototype p = prototypes[i];
            double rank = p.QualityScore * Math.Log(1.0 + p.SampleCount);
            if (rank < weakestRank || (Math.Abs(rank - weakestRank) < 1e-9 && p.UpdatedAtUnixSeconds < weakestTime))
            {
                weakestRank = rank;
                weakestTime = p.UpdatedAtUnixSeconds;
                weakestIdx = i;
            }
        }
        return weakestIdx;
    }

    private static float MaxSimilarity(ReadOnlySpan<float> embedding, IReadOnlyList<OwnerVoicePrototype> prototypes)
    {
        float best = -1.0f;
        for (int i = 0; i < prototypes.Count; i++)
        {
            float sim = SpeakerEmbeddingMath.CosineSimilarity(embedding, prototypes[i].EmbeddingSpan);
            if (sim > best)
                best = sim;
        }
        return best;
    }

    private static float ComputeQualityScore(int voicedMs, double snrDb)
    {
        double snrComponent = Math.Clamp((snrDb - 15.0) / 15.0, 0.0, 1.0);
        double durationComponent = Math.Clamp((voicedMs - 1_500) / 2_500.0, 0.0, 1.0);
        return (float)(0.4 + 0.4 * snrComponent + 0.2 * durationComponent);
    }

    private static Dictionary<string, DeviceProfileState> CloneProfiles(Dictionary<string, DeviceProfileState> source)
    {
        var copy = new Dictionary<string, DeviceProfileState>(source.Count, StringComparer.Ordinal);
        foreach ((string k, DeviceProfileState v) in source)
            copy[k] = v.Clone();
        return copy;
    }

    private static PathCoordinator GetOrCreateCoordinatorForPath(string normalizedFullPath)
    {
        lock (PathRegistryGate)
        {
            if (PathCoordinators.TryGetValue(normalizedFullPath, out WeakReference<PathCoordinator>? existingRef) &&
                existingRef.TryGetTarget(out PathCoordinator? existing))
            {
                return existing;
            }

            if (PathCoordinators.Count > 64)
            {
                var dead = new List<string>();
                foreach ((string k, WeakReference<PathCoordinator> wr) in PathCoordinators)
                {
                    if (!wr.TryGetTarget(out _))
                        dead.Add(k);
                }
                foreach (string k in dead)
                    PathCoordinators.Remove(k);
            }

            var created = new PathCoordinator();
            PathCoordinators[normalizedFullPath] = new WeakReference<PathCoordinator>(created);
            return created;
        }
    }
}
