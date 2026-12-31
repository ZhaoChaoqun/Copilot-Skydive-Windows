using System.Diagnostics;

namespace Skydive.Core;

public enum FaceAnchorTargetKind
{
    InkText,
    DrawingLabel,
    DrawingShape,
    InkStroke
}

/// <summary>
/// Composite unique identity key preventing cross-display, cross-owner, or cross-kind anchor collisions.
/// </summary>
public readonly record struct FaceAnchorKey(
    nint DisplayHandle,
    int? OwnerPid,
    FaceAnchorTargetKind Kind,
    string AnchorId)
{
    public static FaceAnchorKey Create(
        nint displayHandle,
        int? ownerPid,
        FaceAnchorTargetKind kind,
        string anchorId) =>
        new(
            DisplayHandle: displayHandle,
            OwnerPid: ownerPid is > 0 ? ownerPid : null,
            Kind: kind,
            AnchorId: (anchorId ?? string.Empty).Trim().ToLowerInvariant());
}

/// <summary>
/// Normalized top-left `[0, 1] x [0, 1]` face observation matching Windows WinRT `FaceDetector` coordinates.
/// </summary>
public readonly record struct DetectedFaceObservation
{
    public double Left { get; }
    public double Top { get; }
    public double Width { get; }
    public double Height { get; }
    public double CenterX { get; }
    public double CenterY { get; }
    public double HeadTopX { get; }
    public double HeadTopY { get; }
    public double Area { get; }

    public DetectedFaceObservation(double left, double top, double width, double height)
    {
        double safeLeft = double.IsFinite(left) ? Math.Clamp(left, 0.0, 1.0) : 0.0;
        double safeTop = double.IsFinite(top) ? Math.Clamp(top, 0.0, 1.0) : 0.0;
        double safeWidth = double.IsFinite(width) && width > 0.0 ? Math.Clamp(width, 0.0, 1.0 - safeLeft) : 0.0;
        double safeHeight = double.IsFinite(height) && height > 0.0 ? Math.Clamp(height, 0.0, 1.0 - safeTop) : 0.0;

        Left = safeLeft;
        Top = safeTop;
        Width = safeWidth;
        Height = safeHeight;

        double cx = Math.Clamp(safeLeft + safeWidth * 0.5, FaceAnchorMatcher.MinNormX, FaceAnchorMatcher.MaxNormX);
        double cy = Math.Clamp(safeTop + safeHeight * 0.5, FaceAnchorMatcher.MinNormY, FaceAnchorMatcher.MaxNormY);
        double rawHeadY = safeTop - Math.Max(0.035, safeHeight * 0.18);
        double headY = Math.Clamp(rawHeadY, FaceAnchorMatcher.MinNormY, FaceAnchorMatcher.MaxNormY);

        CenterX = cx;
        CenterY = cy;
        HeadTopX = cx;
        HeadTopY = headY;
        Area = Math.Max(1e-5, safeWidth * safeHeight);
    }

    public static DetectedFaceObservation? FromPixelBox(
        double x,
        double y,
        double width,
        double height,
        int frameWidth,
        int frameHeight)
    {
        if (frameWidth <= 0 || frameHeight <= 0 ||
            !double.IsFinite(x) || !double.IsFinite(y) ||
            !double.IsFinite(width) || !double.IsFinite(height) ||
            width <= 0.0 || height <= 0.0)
        {
            return null;
        }

        return new DetectedFaceObservation(
            x / frameWidth,
            y / frameHeight,
            width / frameWidth,
            height / frameHeight);
    }
}

/// <summary>
/// Full physical bounds and DPI scale of the WGC-captured monitor used to convert normalized face deltas
/// into physical pixel offsets with monitor-accurate deadband thresholds.
/// </summary>
public readonly record struct FaceDisplayGeometry(
    nint DisplayHandle,
    double WidthPx,
    double HeightPx,
    double DpiScale = 1.0)
{
    public bool IsValid =>
        DisplayHandle != 0 &&
        double.IsFinite(WidthPx) && WidthPx > 0.0 &&
        double.IsFinite(HeightPx) && HeightPx > 0.0 &&
        double.IsFinite(DpiScale) && DpiScale > 0.0;

    public double EffectiveDpiScale =>
        double.IsFinite(DpiScale) && DpiScale >= 0.5 ? DpiScale : 1.0;
}

/// <summary>
/// Canonical description of one currently visible desktop overlay item opted into <c>track=face</c>.
/// </summary>
public sealed record FaceTrackedAnchorDescriptor
{
    public string AnchorId { get; }
    public nint DisplayHandle { get; }
    public int? OwnerPid { get; }
    public double BaseNormX { get; }
    public double BaseNormY { get; }
    public OverlayRect? NormBounds { get; }
    public FaceAnchorTargetKind Kind { get; }
    public FaceAnchorKey AnchorKey { get; }

    public FaceTrackedAnchorDescriptor(
        string anchorId,
        nint displayHandle,
        int? ownerPid,
        double baseNormX,
        double baseNormY,
        OverlayRect? normBounds,
        FaceAnchorTargetKind kind)
    {
        AnchorId = (anchorId ?? string.Empty).Trim().ToLowerInvariant();
        DisplayHandle = displayHandle;
        OwnerPid = ownerPid is > 0 ? ownerPid : null;
        BaseNormX = Math.Clamp(double.IsFinite(baseNormX) ? baseNormX : 0.5, FaceAnchorMatcher.MinNormX, FaceAnchorMatcher.MaxNormX);
        BaseNormY = Math.Clamp(double.IsFinite(baseNormY) ? baseNormY : 0.5, FaceAnchorMatcher.MinNormY, FaceAnchorMatcher.MaxNormY);

        if (normBounds is { } rect &&
            double.IsFinite(rect.Left) && double.IsFinite(rect.Top) &&
            double.IsFinite(rect.Width) && double.IsFinite(rect.Height) &&
            rect.Width >= 0.0 && rect.Height >= 0.0)
        {
            NormBounds = rect;
        }
        else
        {
            NormBounds = null;
        }

        Kind = kind;
        AnchorKey = FaceAnchorKey.Create(DisplayHandle, OwnerPid, Kind, AnchorId);
    }
}

/// <summary>
/// Stateful per-anchor filter for multi-face tracking with velocity prediction, EMA smoothing,
/// deadband hysteresis, brief/extended occlusion handling, and full-bounds screen clamping.
/// </summary>
public sealed class FaceAnchorTrackState
{
    public string AnchorId { get; }
    public nint DisplayHandle { get; }
    public int? OwnerPid { get; }
    public FaceAnchorTargetKind Kind { get; set; }
    public double BaseNormX { get; set; }
    public double BaseNormY { get; set; }
    public OverlayRect? NormBounds { get; set; }

    public double? LockedFaceCenterX { get; set; }
    public double? LockedFaceCenterY { get; set; }
    public double? LockedFaceArea { get; set; }
    public bool HasLockedOnce { get; set; }
    public double VelocityX { get; set; }
    public double VelocityY { get; set; }
    public double AnchorOffsetFromFaceX { get; set; }
    public double AnchorOffsetFromFaceY { get; set; }
    public double SmoothedOffsetX { get; set; }
    public double SmoothedOffsetY { get; set; }
    public double PublishedOffsetX { get; set; }
    public double PublishedOffsetY { get; set; }
    public double PublishedNormOffsetX { get; set; }
    public double PublishedNormOffsetY { get; set; }
    public double? LastMatchedAt { get; set; }
    public double? LastUpdatedAt { get; set; }
    public double? UnfoundSince { get; set; }

    public FaceAnchorKey AnchorKey => FaceAnchorKey.Create(DisplayHandle, OwnerPid, Kind, AnchorId);

    public FaceAnchorTrackState(FaceTrackedAnchorDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        AnchorId = descriptor.AnchorId;
        DisplayHandle = descriptor.DisplayHandle;
        OwnerPid = descriptor.OwnerPid;
        Kind = descriptor.Kind;
        BaseNormX = descriptor.BaseNormX;
        BaseNormY = descriptor.BaseNormY;
        NormBounds = descriptor.NormBounds;
    }

    public FaceAnchorTrackState Clone() => new(new FaceTrackedAnchorDescriptor(
        AnchorId, DisplayHandle, OwnerPid, BaseNormX, BaseNormY, NormBounds, Kind))
    {
        LockedFaceCenterX = LockedFaceCenterX,
        LockedFaceCenterY = LockedFaceCenterY,
        LockedFaceArea = LockedFaceArea,
        HasLockedOnce = HasLockedOnce,
        VelocityX = VelocityX,
        VelocityY = VelocityY,
        AnchorOffsetFromFaceX = AnchorOffsetFromFaceX,
        AnchorOffsetFromFaceY = AnchorOffsetFromFaceY,
        SmoothedOffsetX = SmoothedOffsetX,
        SmoothedOffsetY = SmoothedOffsetY,
        PublishedOffsetX = PublishedOffsetX,
        PublishedOffsetY = PublishedOffsetY,
        PublishedNormOffsetX = PublishedNormOffsetX,
        PublishedNormOffsetY = PublishedNormOffsetY,
        LastMatchedAt = LastMatchedAt,
        LastUpdatedAt = LastUpdatedAt,
        UnfoundSince = UnfoundSince
    };
}

/// <summary>
/// Pure, deterministic optimal multi-face assignment, velocity prediction, EMA smoothing (<c>alpha = 0.38</c>),
/// <c>1.5 DIP</c> deadband, brief-occlusion hold (<c>&lt; 1.5s</c>), extended-occlusion lock release (<c>&gt;= 2.5s</c>),
/// full-bounds clamping, and <c>4fps</c> unfound probe backoff (<c>&gt;= 3.0s</c>).
/// </summary>
public static class FaceAnchorMatcher
{
    public const double MinNormX = 0.02;
    public const double MaxNormX = 0.98;
    public const double MinNormY = 0.02;
    public const double MaxNormY = 0.96;
    public const double AreaLogWeight = 0.35;
    public const double MatchGate = 0.22;
    public const double InitialLockGate = 0.42;
    public const double SmoothingAlpha = 0.38;
    public const double VelocitySmoothingAlpha = 0.55;
    public const double MaxVelocityNormPerSec = 4.0;
    public const double DeadbandDip = 1.5;
    public const double OcclusionHoldSeconds = 1.5;
    public const double LockReleaseOcclusionSeconds = 2.5;
    public const double ProbeBackoffSeconds = 3.0;
    public const double ProbeFrameRate = 4.0;
    public const double ProbeMinIntervalSeconds = 1.0 / ProbeFrameRate;
    public const int ExactAssignmentLimit = 6;
    public const double MaxPredictionHorizonSeconds = 0.25;

    public static (double X, double Y)? PredictFaceCenter(FaceAnchorTrackState state, double now)
    {
        if (!state.LockedFaceCenterX.HasValue || !state.LockedFaceCenterY.HasValue)
            return null;

        double rawDt = state.LastMatchedAt.HasValue ? now - state.LastMatchedAt.Value : 0.0;
        double dt = Math.Clamp(rawDt, 0.0, MaxPredictionHorizonSeconds);
        return (
            Math.Clamp(state.LockedFaceCenterX.Value + state.VelocityX * dt, 0.01, 0.99),
            Math.Clamp(state.LockedFaceCenterY.Value + state.VelocityY * dt, 0.01, 0.99)
        );
    }

    public static double? ComputeAssignmentCost(
        FaceAnchorTrackState anchor,
        DetectedFaceObservation face,
        double now)
    {
        if (PredictFaceCenter(anchor, now) is { } pred && anchor.LockedFaceArea is { } prevArea)
        {
            double dist = double.Hypot(face.CenterX - pred.X, face.CenterY - pred.Y);
            double areaTerm = AreaLogWeight * Math.Abs(Math.Log(Math.Max(1e-5, face.Area) / Math.Max(1e-5, prevArea)));
            double cost = dist + areaTerm;
            return cost <= MatchGate ? cost : null;
        }

        double visibleX = Math.Clamp(anchor.BaseNormX + anchor.PublishedNormOffsetX, MinNormX, MaxNormX);
        double visibleY = Math.Clamp(anchor.BaseNormY + anchor.PublishedNormOffsetY, MinNormY, MaxNormY);
        double distToHead = double.Hypot(face.HeadTopX - visibleX, face.HeadTopY - visibleY);
        double distToCenter = double.Hypot(face.CenterX - visibleX, face.CenterY - visibleY);
        double initialDist = Math.Min(distToHead, distToCenter);
        return initialDist <= InitialLockGate ? initialDist : null;
    }

    public static Dictionary<int, int> OptimalAssign(
        IReadOnlyList<FaceAnchorTrackState> anchors,
        IReadOnlyList<DetectedFaceObservation> faces,
        double now)
    {
        int n = anchors.Count;
        int m = faces.Count;
        if (n == 0 || m == 0)
            return new Dictionary<int, int>();

        var candidatesByAnchor = new List<(int FaceIndex, double Cost)>[n];
        for (int a = 0; a < n; a++)
        {
            var list = new List<(int FaceIndex, double Cost)>(m);
            for (int f = 0; f < m; f++)
            {
                if (ComputeAssignmentCost(anchors[a], faces[f], now) is { } cost)
                    list.Add((f, cost));
            }
            list.Sort(static (x, y) => x.Cost.CompareTo(y.Cost));
            if (n <= ExactAssignmentLimit && list.Count > 8)
                list.RemoveRange(8, list.Count - 8);
            candidatesByAnchor[a] = list;
        }

        if (n <= ExactAssignmentLimit)
        {
            int bestMatchCount = -1;
            double bestTotalCost = double.PositiveInfinity;
            int[] bestAssignment = new int[n];
            int[] currentAssignment = new int[n];
            Array.Fill(bestAssignment, -1);
            Array.Fill(currentAssignment, -1);
            bool[] usedFace = new bool[m];

            void Backtrack(int idx, int matchedCount, double totalCost)
            {
                int remaining = n - idx;
                if (matchedCount + remaining < bestMatchCount)
                    return;
                if (matchedCount + remaining == bestMatchCount && totalCost >= bestTotalCost)
                    return;
                if (idx == n)
                {
                    if (matchedCount > bestMatchCount ||
                        (matchedCount == bestMatchCount && totalCost < bestTotalCost - 1e-12))
                    {
                        bestMatchCount = matchedCount;
                        bestTotalCost = totalCost;
                        Array.Copy(currentAssignment, bestAssignment, n);
                    }
                    return;
                }

                foreach (var (faceIdx, cost) in candidatesByAnchor[idx])
                {
                    if (usedFace[faceIdx])
                        continue;
                    usedFace[faceIdx] = true;
                    currentAssignment[idx] = faceIdx;
                    Backtrack(idx + 1, matchedCount + 1, totalCost + cost);
                    currentAssignment[idx] = -1;
                    usedFace[faceIdx] = false;
                }

                Backtrack(idx + 1, matchedCount, totalCost);
            }

            Backtrack(0, 0, 0.0);

            var exactResult = new Dictionary<int, int>(Math.Max(0, bestMatchCount));
            for (int a = 0; a < n; a++)
            {
                if (bestAssignment[a] >= 0)
                    exactResult[a] = bestAssignment[a];
            }
            return exactResult;
        }

        var flat = new List<(int AnchorIndex, int FaceIndex, double Cost)>();
        for (int a = 0; a < n; a++)
        {
            foreach (var (faceIdx, cost) in candidatesByAnchor[a])
                flat.Add((a, faceIdx, cost));
        }
        flat.Sort(static (x, y) => x.Cost.CompareTo(y.Cost));

        var matchedAnchors = new HashSet<int>();
        var matchedFaces = new HashSet<int>();
        var greedyResult = new Dictionary<int, int>();
        foreach (var (a, f, _) in flat)
        {
            if (matchedAnchors.Contains(a) || matchedFaces.Contains(f))
                continue;
            matchedAnchors.Add(a);
            matchedFaces.Add(f);
            greedyResult[a] = f;
        }
        return greedyResult;
    }

    public static Dictionary<FaceAnchorKey, (double Dx, double Dy)> Step(
        IList<FaceAnchorTrackState> states,
        IReadOnlyList<DetectedFaceObservation> faces,
        nint streamDisplayHandle,
        FaceDisplayGeometry geometry,
        double now)
    {
        if (!geometry.IsValid || streamDisplayHandle == 0 || geometry.DisplayHandle != streamDisplayHandle)
            return BuildPublishedOffsets(states);

        var eligibleIndices = new List<int>(states.Count);
        var eligibleStates = new List<FaceAnchorTrackState>(states.Count);
        for (int i = 0; i < states.Count; i++)
        {
            if (states[i].DisplayHandle == streamDisplayHandle)
            {
                eligibleIndices.Add(i);
                eligibleStates.Add(states[i]);
            }
        }

        if (eligibleStates.Count == 0)
            return BuildPublishedOffsets(states);

        var assignments = OptimalAssign(eligibleStates, faces, now);
        double deadbandPx = DeadbandDip * geometry.EffectiveDpiScale;

        for (int localIdx = 0; localIdx < eligibleIndices.Count; localIdx++)
        {
            var st = states[eligibleIndices[localIdx]];
            if (assignments.TryGetValue(localIdx, out int faceIdx))
            {
                var face = faces[faceIdx];
                if (st.LockedFaceCenterX is { } prevX && st.LockedFaceCenterY is { } prevY)
                {
                    double dt = st.LastMatchedAt.HasValue ? now - st.LastMatchedAt.Value : 0.0;
                    if (dt >= 0.004 && dt <= 0.5)
                    {
                        double clampedVx = Math.Clamp((face.CenterX - prevX) / dt, -MaxVelocityNormPerSec, MaxVelocityNormPerSec);
                        double clampedVy = Math.Clamp((face.CenterY - prevY) / dt, -MaxVelocityNormPerSec, MaxVelocityNormPerSec);
                        st.VelocityX += VelocitySmoothingAlpha * (clampedVx - st.VelocityX);
                        st.VelocityY += VelocitySmoothingAlpha * (clampedVy - st.VelocityY);
                    }
                    else
                    {
                        st.VelocityX = 0.0;
                        st.VelocityY = 0.0;
                    }

                    st.LockedFaceCenterX = face.CenterX;
                    st.LockedFaceCenterY = face.CenterY;
                    st.LockedFaceArea = face.Area;
                    st.LastMatchedAt = now;
                    st.LastUpdatedAt = now;
                    st.UnfoundSince = null;

                    ApplyFaceTrackingTranslation(st, face.CenterX, face.CenterY, geometry, deadbandPx);
                }
                else if (st.HasLockedOnce)
                {
                    // Reacquired after extended-occlusion lock release: preserve head-relative offset
                    // and smoothly EMA-glide onto the returning face's new position.
                    st.LockedFaceCenterX = face.CenterX;
                    st.LockedFaceCenterY = face.CenterY;
                    st.LockedFaceArea = face.Area;
                    st.VelocityX = 0.0;
                    st.VelocityY = 0.0;
                    st.LastMatchedAt = now;
                    st.LastUpdatedAt = now;
                    st.UnfoundSince = null;

                    ApplyFaceTrackingTranslation(st, face.CenterX, face.CenterY, geometry, deadbandPx);
                }
                else
                {
                    // Initial lock: bind head-relative offset at current placement (zero snap jump).
                    st.AnchorOffsetFromFaceX = st.BaseNormX - face.CenterX;
                    st.AnchorOffsetFromFaceY = st.BaseNormY - face.CenterY;
                    st.HasLockedOnce = true;
                    st.LockedFaceCenterX = face.CenterX;
                    st.LockedFaceCenterY = face.CenterY;
                    st.LockedFaceArea = face.Area;
                    st.VelocityX = 0.0;
                    st.VelocityY = 0.0;
                    st.LastMatchedAt = now;
                    st.LastUpdatedAt = now;
                    st.UnfoundSince = null;
                }
            }
            else
            {
                double unfoundStart = st.UnfoundSince ?? now;
                st.UnfoundSince = unfoundStart;
                double elapsed = Math.Max(0.0, now - unfoundStart);
                if (elapsed >= LockReleaseOcclusionSeconds)
                {
                    st.LockedFaceCenterX = null;
                    st.LockedFaceCenterY = null;
                    st.LockedFaceArea = null;
                    st.VelocityX = 0.0;
                    st.VelocityY = 0.0;
                }
                else if (elapsed >= OcclusionHoldSeconds)
                {
                    st.VelocityX = 0.0;
                    st.VelocityY = 0.0;
                }
                else
                {
                    st.VelocityX *= 0.5;
                    st.VelocityY *= 0.5;
                }
                st.LastUpdatedAt = now;
            }
        }

        return BuildPublishedOffsets(states);
    }

    private static void ApplyFaceTrackingTranslation(
        FaceAnchorTrackState st,
        double faceCenterX,
        double faceCenterY,
        FaceDisplayGeometry geometry,
        double deadbandPx)
    {
        double targetNormX = Math.Clamp(faceCenterX + st.AnchorOffsetFromFaceX, MinNormX, MaxNormX);
        double targetNormY = Math.Clamp(faceCenterY + st.AnchorOffsetFromFaceY, MinNormY, MaxNormY);

        double rawDx = (targetNormX - st.BaseNormX) * geometry.WidthPx;
        double rawDy = (targetNormY - st.BaseNormY) * geometry.HeightPx;

        // Clamp full annotation bounds inside `[0, WidthPx] x [0, HeightPx]` so edge-adjacent
        // shapes and labels never drift offscreen.
        if (st.NormBounds is { } nb)
        {
            double minDx = -Math.Max(0.0, nb.Left) * geometry.WidthPx;
            double maxDx = Math.Max(0.0, 1.0 - nb.Right) * geometry.WidthPx;
            double minDy = -Math.Max(0.0, nb.Top) * geometry.HeightPx;
            double maxDy = Math.Max(0.0, 1.0 - nb.Bottom) * geometry.HeightPx;
            rawDx = Math.Clamp(rawDx, minDx, maxDx);
            rawDy = Math.Clamp(rawDy, minDy, maxDy);
        }

        st.SmoothedOffsetX += SmoothingAlpha * (rawDx - st.SmoothedOffsetX);
        st.SmoothedOffsetY += SmoothingAlpha * (rawDy - st.SmoothedOffsetY);

        double deltaFromPublished = double.Hypot(
            st.SmoothedOffsetX - st.PublishedOffsetX,
            st.SmoothedOffsetY - st.PublishedOffsetY);
        if (deltaFromPublished >= deadbandPx)
        {
            st.PublishedOffsetX = st.SmoothedOffsetX;
            st.PublishedOffsetY = st.SmoothedOffsetY;
            st.PublishedNormOffsetX = st.PublishedOffsetX / Math.Max(1.0, geometry.WidthPx);
            st.PublishedNormOffsetY = st.PublishedOffsetY / Math.Max(1.0, geometry.HeightPx);
        }
    }

    public static Dictionary<FaceAnchorKey, (double Dx, double Dy)> BuildPublishedOffsets(
        IEnumerable<FaceAnchorTrackState> states)
    {
        var result = new Dictionary<FaceAnchorKey, (double Dx, double Dy)>();
        foreach (var st in states)
            result[st.AnchorKey] = (st.PublishedOffsetX, st.PublishedOffsetY);
        return result;
    }

    public static bool ShouldUseProbeBackoff(
        IEnumerable<FaceAnchorTrackState> states,
        nint displayHandle,
        double now)
    {
        bool anyRelevant = false;
        foreach (var st in states)
        {
            if (displayHandle != 0 && st.DisplayHandle != displayHandle)
                continue;
            anyRelevant = true;
            if (st.UnfoundSince is not { } since || now - since < ProbeBackoffSeconds)
                return false;
        }
        return anyRelevant;
    }
}

/// <summary>
/// Frame packet handed from WGC capture to <see cref="FaceAnchorTracker"/>.
/// Any attached native <see cref="Payload"/> is guaranteed to be disposed either immediately on drop
/// or in <c>finally</c> after detector execution finishes.
/// </summary>
public sealed class FaceTrackingFrameInput : IDisposable
{
    private int _disposed;

    public nint DisplayHandle { get; }
    public int Width { get; }
    public int Height { get; }
    public double TimestampSeconds { get; }
    public long? CaptureRevision { get; }
    public object? Payload { get; }

    public FaceTrackingFrameInput(
        nint displayHandle,
        int width,
        int height,
        double timestampSeconds,
        object? payload = null,
        long? captureRevision = null)
    {
        DisplayHandle = displayHandle;
        Width = width;
        Height = height;
        TimestampSeconds = timestampSeconds;
        Payload = payload;
        CaptureRevision = captureRevision;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && Payload is IDisposable d)
            d.Dispose();
    }
}

/// <summary>
/// Pure-Core opt-in screen-stream face anchor tracker with:
/// <list type="bullet">
///   <item>Strict 0-FPS / 0-CPU dormancy when zero visible <c>track=face</c> anchors exist;</item>
///   <item>Physical single-flight detector execution strictly decoupled from logical <c>TrackingEpoch</c> so rapid stop/reconcile/clear never stacks concurrent detector runs or commits stale offsets;</item>
///   <item>30fps upper-bound pacing plus <c>4fps</c> unfound probe backoff after 3.0s without faces;</item>
///   <item>Deterministic injectable detector, stream controller, and monotonic clock for CI tests.</item>
/// </list>
/// </summary>
public sealed class FaceAnchorTracker : IDisposable
{
    public const int MaxFrameRate = 30;
    public const double ActiveMinIntervalSeconds = 1.0 / MaxFrameRate;

    public delegate Task<IReadOnlyList<DetectedFaceObservation>> FaceDetectorDelegate(
        FaceTrackingFrameInput frame,
        CancellationToken ct);

    public delegate bool StreamControlDelegate(
        bool enabled,
        nint targetDisplayHandle,
        Action<FaceTrackingFrameInput>? onFrame);

    private readonly object _gate = new();
    private readonly object _streamControlGate = new();
    private readonly FaceDetectorDelegate _detector;
    private readonly StreamControlDelegate _streamControl;
    private readonly Func<double> _nowProvider;
    private readonly Func<long>? _authorizationRevisionProvider;

    private bool _disposed;
    private bool _isActive;
    private nint _activeTargetDisplayHandle;
    private bool _appliedStreamEnabled;
    private nint _appliedStreamDisplayHandle;
    private long _trackingEpoch;
    private bool _physicalDetectorInFlight;
    private double _lastDetectorRunAt = double.NegativeInfinity;
    private bool _inProbeBackoff;
    private List<FaceAnchorTrackState> _states = [];
    private readonly Dictionary<nint, FaceDisplayGeometry> _geometriesByDisplay = [];
    private int _processedFrameCount;
    private int _droppedStaleFrameCount;

    public event Action<IReadOnlyDictionary<FaceAnchorKey, (double Dx, double Dy)>, long>? OffsetsUpdated;

    public FaceAnchorTracker(
        FaceDetectorDelegate detector,
        StreamControlDelegate streamControl,
        Func<double>? nowProvider = null,
        Func<long>? authorizationRevisionProvider = null)
    {
        _detector = detector ?? throw new ArgumentNullException(nameof(detector));
        _streamControl = streamControl ?? throw new ArgumentNullException(nameof(streamControl));
        _nowProvider = nowProvider ?? DefaultMonotonicSeconds;
        _authorizationRevisionProvider = authorizationRevisionProvider;
    }

    private static double DefaultMonotonicSeconds() =>
        Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    public bool IsTrackingActive
    {
        get { lock (_gate) return _isActive; }
    }

    public bool IsInProbeBackoffMode
    {
        get { lock (_gate) return _inProbeBackoff; }
    }

    public bool IsPhysicalDetectorInFlight
    {
        get { lock (_gate) return _physicalDetectorInFlight; }
    }

    public int ActiveAnchorCount
    {
        get { lock (_gate) return _states.Count; }
    }

    public long TrackingEpoch
    {
        get { lock (_gate) return _trackingEpoch; }
    }

    public nint ActiveTargetDisplayHandle
    {
        get { lock (_gate) return _activeTargetDisplayHandle; }
    }

    public int ProcessedFrameCount
    {
        get { lock (_gate) return _processedFrameCount; }
    }

    public int DroppedStaleFrameCount
    {
        get { lock (_gate) return _droppedStaleFrameCount; }
    }

    public IReadOnlyDictionary<FaceAnchorKey, (double Dx, double Dy)> GetCurrentOffsets()
    {
        lock (_gate)
            return FaceAnchorMatcher.BuildPublishedOffsets(_states);
    }

    public IReadOnlyList<FaceAnchorTrackState> GetTrackStatesSnapshot()
    {
        lock (_gate)
            return _states.Select(static s => s.Clone()).ToArray();
    }

    public void UpdateDisplayGeometry(FaceDisplayGeometry geometry)
    {
        if (!geometry.IsValid)
            return;

        bool geometryChanged = false;
        lock (_gate)
        {
            if (_disposed)
                return;
            if (_geometriesByDisplay.TryGetValue(geometry.DisplayHandle, out var prev) && prev == geometry)
                return;
            _geometriesByDisplay[geometry.DisplayHandle] = geometry;
            if (_isActive && _activeTargetDisplayHandle == geometry.DisplayHandle)
            {
                _trackingEpoch++;
                geometryChanged = true;
            }
        }

        if (geometryChanged)
            PublishOffsets(GetCurrentOffsets(), TrackingEpoch);
    }

    /// <summary>
    /// Reconciles active visible desktop <c>track=face</c> anchors. Immediately drops to strict 0-FPS dormancy
    /// when <paramref name="descriptors"/> is empty (or contains no valid-display descriptors).
    /// </summary>
    public void ReconcileAnchors(
        IReadOnlyList<FaceTrackedAnchorDescriptor> descriptors,
        FaceDisplayGeometry? geometry = null)
    {
        ArgumentNullException.ThrowIfNull(descriptors);

        Dictionary<FaceAnchorKey, (double Dx, double Dy)> nextOffsets;
        long epochSnapshot;

        lock (_gate)
        {
            if (_disposed)
                return;

            bool geometryChanged = false;
            if (geometry is { IsValid: true } g)
            {
                if (!_geometriesByDisplay.TryGetValue(g.DisplayHandle, out var prevGeom) || prevGeom != g)
                {
                    _geometriesByDisplay[g.DisplayHandle] = g;
                    geometryChanged = true;
                }
            }

            var previousKeys = new HashSet<FaceAnchorKey>(_states.Select(static s => s.AnchorKey));
            var existingByKey = new Dictionary<FaceAnchorKey, FaceAnchorTrackState>(_states.Count);
            foreach (var st in _states)
                existingByKey[st.AnchorKey] = st;

            // Filter out unknown/invalid display handles and deduplicate gracefully (latest wins).
            var dedupedReversed = new List<FaceTrackedAnchorDescriptor>(descriptors.Count);
            var seenKeys = new HashSet<FaceAnchorKey>();
            for (int i = descriptors.Count - 1; i >= 0; i--)
            {
                var d = descriptors[i];
                if (d is null || d.DisplayHandle == 0 || string.IsNullOrEmpty(d.AnchorId))
                    continue;
                if (seenKeys.Add(d.AnchorKey))
                    dedupedReversed.Add(d);
            }
            dedupedReversed.Reverse();

            var nextStates = new List<FaceAnchorTrackState>(dedupedReversed.Count);
            foreach (var desc in dedupedReversed)
            {
                if (existingByKey.TryGetValue(desc.AnchorKey, out var existing))
                {
                    double baseJump = double.Hypot(
                        existing.BaseNormX - desc.BaseNormX,
                        existing.BaseNormY - desc.BaseNormY);
                    if (baseJump > 0.12)
                    {
                        nextStates.Add(new FaceAnchorTrackState(desc));
                    }
                    else if (baseJump > 0.005)
                    {
                        if (existing.LockedFaceCenterX is { } lx && existing.LockedFaceCenterY is { } ly)
                        {
                            existing.AnchorOffsetFromFaceX = desc.BaseNormX - lx;
                            existing.AnchorOffsetFromFaceY = desc.BaseNormY - ly;
                        }
                        existing.BaseNormX = desc.BaseNormX;
                        existing.BaseNormY = desc.BaseNormY;
                        existing.NormBounds = desc.NormBounds;
                        existing.SmoothedOffsetX = 0.0;
                        existing.SmoothedOffsetY = 0.0;
                        existing.PublishedOffsetX = 0.0;
                        existing.PublishedOffsetY = 0.0;
                        existing.PublishedNormOffsetX = 0.0;
                        existing.PublishedNormOffsetY = 0.0;
                        existing.Kind = desc.Kind;
                        nextStates.Add(existing);
                    }
                    else
                    {
                        existing.NormBounds = desc.NormBounds;
                        existing.Kind = desc.Kind;
                        nextStates.Add(existing);
                    }
                }
                else
                {
                    nextStates.Add(new FaceAnchorTrackState(desc));
                }
            }

            _states = nextStates;
            var nextKeys = new HashSet<FaceAnchorKey>(nextStates.Select(static s => s.AnchorKey));
            if (!nextKeys.SetEquals(previousKeys) || geometryChanged)
                _trackingEpoch++;

            if (nextStates.Count == 0)
            {
                _isActive = false;
                _activeTargetDisplayHandle = 0;
                _inProbeBackoff = false;
                _lastDetectorRunAt = double.NegativeInfinity;
                _trackingEpoch++;
                nextOffsets = new Dictionary<FaceAnchorKey, (double Dx, double Dy)>();
                epochSnapshot = _trackingEpoch;
            }
            else
            {
                nint desiredDisplay = nextStates[0].DisplayHandle;
                if (!_isActive || _activeTargetDisplayHandle != desiredDisplay)
                {
                    _isActive = true;
                    _activeTargetDisplayHandle = desiredDisplay;
                    _inProbeBackoff = false;
                    _lastDetectorRunAt = double.NegativeInfinity;
                    _trackingEpoch++;
                }
                nextOffsets = FaceAnchorMatcher.BuildPublishedOffsets(nextStates);
                epochSnapshot = _trackingEpoch;
            }
        }

        SyncStreamControlSerialized();

        PublishOffsets(nextOffsets, epochSnapshot);
    }

    public void Stop()
    {
        long epochSnapshot;
        lock (_gate)
        {
            _isActive = false;
            _activeTargetDisplayHandle = 0;
            _inProbeBackoff = false;
            _lastDetectorRunAt = double.NegativeInfinity;
            _trackingEpoch++;
            _states = [];
            epochSnapshot = _trackingEpoch;
        }

        SyncStreamControlSerialized();

        PublishOffsets(new Dictionary<FaceAnchorKey, (double Dx, double Dy)>(), epochSnapshot);
    }

    /// <summary>
    /// Serializes all <see cref="_streamControl"/> transitions and always converges to the latest
    /// authoritative <c>(_isActive, _activeTargetDisplayHandle)</c> state so a late <c>ReconcileAnchors</c>
    /// can never re-enable capture after a concurrent <see cref="Stop"/> or <see cref="Dispose"/>,
    /// and a rejected enable (e.g. while screen access is temporarily disabled) never poisons cached state.
    /// </summary>
    public void ResyncStreamControl() => SyncStreamControlSerialized(forceResync: true);

    private void SyncStreamControlSerialized(bool forceResync = false)
    {
        lock (_streamControlGate)
        {
            bool desiredEnabled;
            nint desiredDisplay;
            lock (_gate)
            {
                desiredEnabled = !_disposed && _isActive && _states.Count > 0 && _activeTargetDisplayHandle != 0;
                desiredDisplay = desiredEnabled ? _activeTargetDisplayHandle : 0;
            }

            if (!forceResync &&
                desiredEnabled == _appliedStreamEnabled &&
                desiredDisplay == _appliedStreamDisplayHandle)
            {
                return;
            }

            bool applied = _streamControl(desiredEnabled, desiredDisplay, desiredEnabled ? OnIncomingFrame : null);
            if (desiredEnabled)
            {
                if (applied)
                {
                    _appliedStreamEnabled = true;
                    _appliedStreamDisplayHandle = desiredDisplay;
                }
                else
                {
                    _appliedStreamEnabled = false;
                    _appliedStreamDisplayHandle = 0;
                }
            }
            else
            {
                _appliedStreamEnabled = false;
                _appliedStreamDisplayHandle = 0;
            }
        }
    }

    /// <summary>
    /// Entry point invoked by WGC or deterministic tests when a screen frame arrives.
    /// Guarantees single-flight drop-stale-frame execution, 30fps upper cap, 4fps unfound probe backoff,
    /// and deterministic disposal of <see cref="FaceTrackingFrameInput"/> on both drop and completion.
    /// </summary>
    public Task ProcessIncomingFrameAsync(FaceTrackingFrameInput frame, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(frame);

        long expectedEpoch;
        nint targetDisplay;
        double timestamp = double.IsFinite(frame.TimestampSeconds) && frame.TimestampSeconds > 0.0
            ? frame.TimestampSeconds
            : _nowProvider();

        lock (_gate)
        {
            if (_disposed || !_isActive || _states.Count == 0 ||
                frame.DisplayHandle == 0 || frame.DisplayHandle != _activeTargetDisplayHandle)
            {
                frame.Dispose();
                return Task.CompletedTask;
            }

            if (_authorizationRevisionProvider is { } revProvider &&
                frame.CaptureRevision is { } captureRev &&
                revProvider() != captureRev)
            {
                frame.Dispose();
                return Task.CompletedTask;
            }

            if (_physicalDetectorInFlight)
            {
                _droppedStaleFrameCount++;
                frame.Dispose();
                return Task.CompletedTask;
            }

            bool backoff = FaceAnchorMatcher.ShouldUseProbeBackoff(_states, frame.DisplayHandle, timestamp);
            _inProbeBackoff = backoff;
            double minInterval = backoff ? FaceAnchorMatcher.ProbeMinIntervalSeconds : ActiveMinIntervalSeconds;
            if (timestamp - _lastDetectorRunAt < minInterval - 1e-6)
            {
                _droppedStaleFrameCount++;
                frame.Dispose();
                return Task.CompletedTask;
            }

            _physicalDetectorInFlight = true;
            _lastDetectorRunAt = timestamp;
            expectedEpoch = _trackingEpoch;
            targetDisplay = frame.DisplayHandle;
        }

        return ExecuteDetectorSingleFlightAsync(frame, expectedEpoch, targetDisplay, timestamp, ct);
    }

    private void OnIncomingFrame(FaceTrackingFrameInput frame)
    {
        _ = ProcessIncomingFrameAsync(frame, CancellationToken.None);
    }

    private async Task ExecuteDetectorSingleFlightAsync(
        FaceTrackingFrameInput frame,
        long expectedEpoch,
        nint targetDisplay,
        double timestamp,
        CancellationToken ct)
    {
        IReadOnlyList<DetectedFaceObservation> faces = [];
        try
        {
            faces = await _detector(frame, ct).ConfigureAwait(false) ?? [];
        }
        catch
        {
            faces = [];
        }
        finally
        {
            try
            {
                frame.Dispose();
            }
            catch
            {
                // Ignore payload disposal errors so single-flight flag is always released.
            }
        }

        Dictionary<FaceAnchorKey, (double Dx, double Dy)>? published = null;
        long commitEpoch = 0;

        lock (_gate)
        {
            _physicalDetectorInFlight = false;
            _processedFrameCount++;

            if (_disposed || !_isActive || _trackingEpoch != expectedEpoch || _activeTargetDisplayHandle != targetDisplay)
                return;

            if (_authorizationRevisionProvider is { } revProvider &&
                frame.CaptureRevision is { } captureRev &&
                revProvider() != captureRev)
            {
                return;
            }

            if (!_geometriesByDisplay.TryGetValue(targetDisplay, out var geometry) || !geometry.IsValid)
                return;

            published = FaceAnchorMatcher.Step(_states, faces, targetDisplay, geometry, timestamp);
            _inProbeBackoff = FaceAnchorMatcher.ShouldUseProbeBackoff(_states, targetDisplay, timestamp);
            commitEpoch = _trackingEpoch;
        }

        if (published is not null)
            PublishOffsets(published, commitEpoch);
    }

    private void PublishOffsets(IReadOnlyDictionary<FaceAnchorKey, (double Dx, double Dy)> offsets, long epoch)
    {
        OffsetsUpdated?.Invoke(offsets, epoch);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _isActive = false;
            _activeTargetDisplayHandle = 0;
            _inProbeBackoff = false;
            _trackingEpoch++;
            _states = [];
        }

        SyncStreamControlSerialized();
    }
}
