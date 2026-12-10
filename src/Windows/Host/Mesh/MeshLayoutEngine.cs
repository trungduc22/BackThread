using BackThread.Transport;

namespace BackThread.Host.Mesh;

public sealed record EdgeCrossingDecision(
    string SourceNodeId,
    string TargetNodeId,
    ScreenEdge ExitEdge,
    ScreenEdge EntryEdge,
    int NormalizedCoordinate, // 0..65535 along shared perpendicular axis
    int TargetX,
    int TargetY);

/// <summary>
/// 2D virtual desktop screen arrangement and edge-crossing router shared across Windows Master and Peer nodes.
/// Supports mismatched monitor resolutions/DPI scales via proportional shared-edge mapping, corner dead-zones,
/// and anti-accidental dwell timing.
/// </summary>
public sealed class MeshLayoutEngine
{
    public const int DefaultSnapGapPx = 120;
    private readonly Lock gate = new();
    private readonly Dictionary<string, MeshNodeLayout> nodes = new(StringComparer.OrdinalIgnoreCase);

    public MeshNodeLayout[] Snapshot()
    {
        lock (gate)
            return nodes.Values
                .OrderByDescending(n => n.IsLocal)
                .ThenBy(n => n.LayoutX)
                .ThenBy(n => n.LayoutY)
                .ThenBy(n => n.NodeId, StringComparer.OrdinalIgnoreCase)
                .ToArray();
    }

    public MeshNodeLayout? GetNode(string nodeId)
    {
        lock (gate)
            return nodes.TryGetValue(nodeId, out var n) ? n : null;
    }

    public void UpsertNode(MeshNodeLayout node, bool preserveSavedPosition = true)
    {
        lock (gate)
        {
            if (preserveSavedPosition && nodes.TryGetValue(node.NodeId, out var existing))
            {
                nodes[node.NodeId] = node with
                {
                    LayoutX = existing.LayoutX,
                    LayoutY = existing.LayoutY
                };
                return;
            }

            if (!node.IsLocal && node.LayoutX == 0 && node.LayoutY == 0 && nodes.Count > 0)
            {
                int rightMost = nodes.Values.Max(n => n.LayoutX + Math.Max(n.Width, 640));
                nodes[node.NodeId] = node with { LayoutX = rightMost, LayoutY = 0 };
            }
            else
            {
                nodes[node.NodeId] = node;
            }
        }
    }

    public void MarkOffline(string nodeId)
    {
        lock (gate)
        {
            if (nodes.TryGetValue(nodeId, out var existing))
                nodes[nodeId] = existing with { Online = false };
        }
    }

    public void RemoveNode(string nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId)) return;
        lock (gate)
            nodes.Remove(nodeId);
    }

    public void RenameNode(string oldNodeId, string newNodeId)
    {
        if (string.IsNullOrWhiteSpace(oldNodeId) || string.IsNullOrWhiteSpace(newNodeId) ||
            string.Equals(oldNodeId, newNodeId, StringComparison.OrdinalIgnoreCase))
            return;

        lock (gate)
        {
            if (!nodes.TryGetValue(oldNodeId, out var oldNode))
                return;
            nodes.Remove(oldNodeId);
            if (!nodes.ContainsKey(newNodeId))
                nodes[newNodeId] = oldNode with { NodeId = newNodeId };
        }
    }

    public void ApplyPositions(IEnumerable<MeshNodePositionUpdate> updates)
    {
        lock (gate)
        {
            foreach (var u in updates)
            {
                if (nodes.TryGetValue(u.NodeId, out var existing))
                {
                    int x = Math.Clamp(u.LayoutX, -16384, 16384);
                    int y = Math.Clamp(u.LayoutY, -16384, 16384);
                    nodes[u.NodeId] = existing with { LayoutX = x, LayoutY = y };
                }
            }
        }
    }

    public void LoadSavedLayout(IEnumerable<MeshNodeLayout> saved, string? currentLocalNodeId = null)
    {
        lock (gate)
        {
            foreach (var n in saved)
            {
                if (string.IsNullOrWhiteSpace(n.NodeId)) continue;
                if (n.IsLocal && !string.IsNullOrWhiteSpace(currentLocalNodeId) &&
                    !string.Equals(n.NodeId, currentLocalNodeId, StringComparison.OrdinalIgnoreCase))
                {
                    // Migrate saved local position to the active local node ID rather than keeping a ghost local node.
                    if (!nodes.ContainsKey(currentLocalNodeId))
                        nodes[currentLocalNodeId] = n with { NodeId = currentLocalNodeId, Online = true, IsLocal = true };
                    continue;
                }
                nodes[n.NodeId] = n with { Online = n.IsLocal };
            }
        }
    }

    /// <summary>Returns all screen edges of <paramref name="nodeId"/> that currently have an online KVM/FileDrag neighbor.</summary>
    public ScreenEdge[] GetActiveNeighborEdges(string nodeId, bool requireFileDrag = false)
    {
        lock (gate)
        {
            if (!nodes.TryGetValue(nodeId, out var src)) return [];
            var active = new List<ScreenEdge>(4);
            foreach (ScreenEdge edge in new[] { ScreenEdge.Left, ScreenEdge.Right, ScreenEdge.Top, ScreenEdge.Bottom })
            {
                if (FindNeighborLocked(src, edge, requireFileDrag: requireFileDrag).Count > 0)
                    active.Add(edge);
            }
            return active.ToArray();
        }
    }

    /// <summary>
    /// Resolves whether a cursor at local coordinates (<paramref name="localX"/>, <paramref name="localY"/>)
    /// touching <paramref name="edge"/> of <paramref name="sourceNodeId"/> can cross onto an adjacent online node.
    /// </summary>
    public EdgeCrossingDecision? ResolveEdgeCrossing(
        string sourceNodeId,
        ScreenEdge edge,
        int localX,
        int localY,
        int cornerDeadZonePx = 24,
        bool requireFileDrag = false)
    {
        lock (gate)
        {
            if (!nodes.TryGetValue(sourceNodeId, out var src))
                return null;

            int srcW = Math.Max(src.Width, 1);
            int srcH = Math.Max(src.Height, 1);
            int deadZone = Math.Clamp(cornerDeadZonePx, 0, Math.Min(srcW, srcH) / 4);

            // Corner dead-zone prevents accidental crossings at Start button, Close X, or macOS Hot Corners.
            if (edge is ScreenEdge.Left or ScreenEdge.Right)
            {
                if (localY < deadZone || localY > srcH - deadZone)
                    return null;
            }
            else
            {
                if (localX < deadZone || localX > srcW - deadZone)
                    return null;
            }

            var candidates = FindNeighborLocked(src, edge, requireFileDrag);
            if (candidates.Count == 0)
                return null;

            // Choose candidate whose perpendicular range covers the cursor's virtual coordinate (or closest overlap).
            double virtualCoord = edge is ScreenEdge.Left or ScreenEdge.Right
                ? src.LayoutY + Math.Clamp(localY, 0, srcH)
                : src.LayoutX + Math.Clamp(localX, 0, srcW);

            MeshNodeLayout? chosen = null;
            double bestDistance = double.MaxValue;
            foreach (var cand in candidates)
            {
                double minC = edge is ScreenEdge.Left or ScreenEdge.Right ? cand.LayoutY : cand.LayoutX;
                double maxC = minC + (edge is ScreenEdge.Left or ScreenEdge.Right ? Math.Max(cand.Height, 1) : Math.Max(cand.Width, 1));
                double dist = virtualCoord < minC ? minC - virtualCoord : virtualCoord > maxC ? virtualCoord - maxC : 0;
                if (dist < bestDistance)
                {
                    bestDistance = dist;
                    chosen = cand;
                }
            }

            if (chosen is null || bestDistance > 200)
                return null;

            int dstW = Math.Max(chosen.Width, 1);
            int dstH = Math.Max(chosen.Height, 1);

            // Map proportionally along the shared overlap segment (or normalized source edge when heights differ).
            double norm;
            if (edge is ScreenEdge.Left or ScreenEdge.Right)
            {
                double overlapTop = Math.Max(src.LayoutY, chosen.LayoutY);
                double overlapBottom = Math.Min(src.LayoutY + srcH, chosen.LayoutY + dstH);
                if (overlapBottom > overlapTop + 4)
                {
                    double clampedVirtualY = Math.Clamp(virtualCoord, overlapTop, overlapBottom);
                    double dstRelY = (clampedVirtualY - chosen.LayoutY) / dstH;
                    norm = Math.Clamp(dstRelY, 0.0, 1.0);
                }
                else
                {
                    norm = Math.Clamp((double)localY / srcH, 0.0, 1.0);
                }
            }
            else
            {
                double overlapLeft = Math.Max(src.LayoutX, chosen.LayoutX);
                double overlapRight = Math.Min(src.LayoutX + srcW, chosen.LayoutX + dstW);
                if (overlapRight > overlapLeft + 4)
                {
                    double clampedVirtualX = Math.Clamp(virtualCoord, overlapLeft, overlapRight);
                    double dstRelX = (clampedVirtualX - chosen.LayoutX) / dstW;
                    norm = Math.Clamp(dstRelX, 0.0, 1.0);
                }
                else
                {
                    norm = Math.Clamp((double)localX / srcW, 0.0, 1.0);
                }
            }

            int normInt = (int)Math.Round(norm * 65535.0);
            ScreenEdge entryEdge = Opposite(edge);
            var (tx, ty) = MapEntryPoint(entryEdge, normInt, dstW, dstH);

            return new EdgeCrossingDecision(src.NodeId, chosen.NodeId, edge, entryEdge, normInt, tx, ty);
        }
    }

    /// <summary>
    /// Detects whether virtual screen coordinate (<paramref name="x"/>, <paramref name="y"/>) lies on
    /// an outer perimeter edge of <paramref name="metrics"/> (ignoring internal seams between monitors).
    /// </summary>
    public static ScreenEdge? DetectVirtualOuterEdge(int x, int y, ScreenMetricsSnapshot metrics, int thresholdPx = 1)
    {
        int thresh = Math.Max(0, thresholdPx);
        int left = metrics.OriginX;
        int top = metrics.OriginY;
        int right = metrics.OriginX + Math.Max(metrics.Width, 1) - 1;
        int bottom = metrics.OriginY + Math.Max(metrics.Height, 1) - 1;

        if (x <= left + thresh) return ScreenEdge.Left;
        if (x >= right - thresh) return ScreenEdge.Right;
        if (y <= top + thresh) return ScreenEdge.Top;
        if (y >= bottom - thresh) return ScreenEdge.Bottom;
        return null;
    }

    /// <summary>
    /// Shifts any nodes overlapping <paramref name="anchorNodeId"/> out to its nearest outer edge
    /// (for example when plugging in an external HDMI monitor widens the local Virtual Desktop).
    /// </summary>
    public bool ResolveOverlapsWithNode(string anchorNodeId, int previousWidth = 0, int previousHeight = 0)
    {
        lock (gate)
        {
            if (!nodes.TryGetValue(anchorNodeId, out var anchor))
                return false;

            int aW = Math.Max(anchor.Width, 1);
            int aH = Math.Max(anchor.Height, 1);
            int aLeft = anchor.LayoutX;
            int aRight = aLeft + aW;
            int aTop = anchor.LayoutY;
            int aBottom = aTop + aH;
            bool movedAny = false;

            foreach (string key in nodes.Keys.ToArray())
            {
                if (string.Equals(key, anchorNodeId, StringComparison.OrdinalIgnoreCase))
                    continue;

                var cand = nodes[key];
                int cW = Math.Max(cand.Width, 1);
                int cH = Math.Max(cand.Height, 1);
                int cLeft = cand.LayoutX;
                int cRight = cLeft + cW;
                int cTop = cand.LayoutY;
                int cBottom = cTop + cH;

                if (!RangesOverlap(aLeft, aRight, cLeft, cRight) || !RangesOverlap(aTop, aBottom, cTop, cBottom))
                    continue;

                int newX = cLeft;
                int newY = cTop;

                if (previousWidth > 0 && aW > previousWidth && cLeft >= aLeft + previousWidth - 160)
                {
                    newX = aRight;
                }
                else if (previousHeight > 0 && aH > previousHeight && cTop >= aTop + previousHeight - 160)
                {
                    newY = aBottom;
                }
                else if (cLeft >= aLeft + aW / 2 && cTop >= aTop - 40 && cBottom <= aBottom + 40)
                {
                    newX = aRight;
                }
                else
                {
                    int dRight = Math.Abs(aRight - cLeft);
                    int dLeft = Math.Abs((aLeft - cW) - cLeft);
                    int dBottom = Math.Abs(aBottom - cTop);
                    int dTop = Math.Abs((aTop - cH) - cTop);
                    int best = Math.Min(Math.Min(dRight, dLeft), Math.Min(dBottom, dTop));
                    if (best == dRight) newX = aRight;
                    else if (best == dLeft) newX = aLeft - cW;
                    else if (best == dBottom) newY = aBottom;
                    else newY = aTop - cH;
                }

                nodes[key] = cand with
                {
                    LayoutX = Math.Clamp(newX, -16384, 16384),
                    LayoutY = Math.Clamp(newY, -16384, 16384)
                };
                movedAny = true;
            }

            return movedAny;
        }
    }

    public static ScreenEdge Opposite(ScreenEdge edge) => edge switch
    {
        ScreenEdge.Left => ScreenEdge.Right,
        ScreenEdge.Right => ScreenEdge.Left,
        ScreenEdge.Top => ScreenEdge.Bottom,
        ScreenEdge.Bottom => ScreenEdge.Top,
        _ => ScreenEdge.Left
    };

    public static (int X, int Y) MapEntryPoint(ScreenEdge entryEdge, int normalizedCoord, int width, int height, int inset = 4)
    {
        int w = Math.Max(width, 2);
        int h = Math.Max(height, 2);
        double frac = Math.Clamp(normalizedCoord / 65535.0, 0.0, 1.0);
        int clampedInset = Math.Clamp(inset, 1, Math.Max(1, Math.Min(w, h) / 4));
        return entryEdge switch
        {
            ScreenEdge.Left => (clampedInset, Math.Clamp((int)Math.Round(frac * (h - 1)), clampedInset, h - 1 - clampedInset)),
            ScreenEdge.Right => (w - 1 - clampedInset, Math.Clamp((int)Math.Round(frac * (h - 1)), clampedInset, h - 1 - clampedInset)),
            ScreenEdge.Top => (Math.Clamp((int)Math.Round(frac * (w - 1)), clampedInset, w - 1 - clampedInset), clampedInset),
            ScreenEdge.Bottom => (Math.Clamp((int)Math.Round(frac * (w - 1)), clampedInset, w - 1 - clampedInset), h - 1 - clampedInset),
            _ => (w / 2, h / 2)
        };
    }

    private List<MeshNodeLayout> FindNeighborLocked(MeshNodeLayout src, ScreenEdge edge, bool requireFileDrag)
    {
        var result = new List<MeshNodeLayout>();
        int srcLeft = src.LayoutX;
        int srcRight = src.LayoutX + Math.Max(src.Width, 1);
        int srcTop = src.LayoutY;
        int srcBottom = src.LayoutY + Math.Max(src.Height, 1);

        foreach (var cand in nodes.Values)
        {
            if (string.Equals(cand.NodeId, src.NodeId, StringComparison.OrdinalIgnoreCase)) continue;
            if (!cand.Online) continue;
            if (!cand.SupportsKvm) continue;
            if (requireFileDrag && !cand.SupportsFileDrag) continue;

            int cLeft = cand.LayoutX;
            int cRight = cand.LayoutX + Math.Max(cand.Width, 1);
            int cTop = cand.LayoutY;
            int cBottom = cand.LayoutY + Math.Max(cand.Height, 1);

            bool touches = edge switch
            {
                ScreenEdge.Right => Math.Abs(cLeft - srcRight) <= DefaultSnapGapPx && RangesOverlap(srcTop, srcBottom, cTop, cBottom),
                ScreenEdge.Left => Math.Abs(srcLeft - cRight) <= DefaultSnapGapPx && RangesOverlap(srcTop, srcBottom, cTop, cBottom),
                ScreenEdge.Bottom => Math.Abs(cTop - srcBottom) <= DefaultSnapGapPx && RangesOverlap(srcLeft, srcRight, cLeft, cRight),
                ScreenEdge.Top => Math.Abs(srcTop - cBottom) <= DefaultSnapGapPx && RangesOverlap(srcLeft, srcRight, cLeft, cRight),
                _ => false
            };

            if (touches) result.Add(cand);
        }
        return result;
    }

    private static bool RangesOverlap(int a0, int a1, int b0, int b1) => Math.Min(a1, b1) > Math.Max(a0, b0);
}

/// <summary>
/// Enforces anti-accidental dwell time before triggering an edge crossing onto a neighboring computer.
/// </summary>
public sealed class EdgeDwellTracker
{
    private ScreenEdge? activeEdge;
    private long contactStartedMs;

    public ScreenEdge? ActiveEdge => activeEdge;

    public bool IsReady(long nowMs, int dwellMs) =>
        activeEdge is not null && (nowMs - contactStartedMs) >= Math.Max(0, dwellMs);

    public void Reset()
    {
        activeEdge = null;
        contactStartedMs = 0;
    }

    /// <summary>
    /// Updates edge contact at <paramref name="nowMs"/>. Returns true once the cursor has dwelled on
    /// <paramref name="edge"/> for at least <paramref name="dwellMs"/> milliseconds.
    /// </summary>
    public bool Update(ScreenEdge? edge, long nowMs, int dwellMs)
    {
        if (edge is null)
        {
            Reset();
            return false;
        }

        if (activeEdge != edge)
        {
            activeEdge = edge;
            contactStartedMs = nowMs;
            return dwellMs <= 0;
        }

        return (nowMs - contactStartedMs) >= Math.Max(0, dwellMs);
    }
}
