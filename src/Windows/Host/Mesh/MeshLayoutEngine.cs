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

    public static ScreenEdge Opposite(ScreenEdge edge) => edge switch
    {
        ScreenEdge.Left => ScreenEdge.Right,
        ScreenEdge.Right => ScreenEdge.Left,
        ScreenEdge.Top => ScreenEdge.Bottom,
        ScreenEdge.Bottom => ScreenEdge.Top,
        _ => ScreenEdge.Left
    };

    public static (int X, int Y) MapEntryPoint(ScreenEdge entryEdge, int normalizedCoord, int width, int height)
    {
        int w = Math.Max(width, 2);
        int h = Math.Max(height, 2);
        double frac = Math.Clamp(normalizedCoord / 65535.0, 0.0, 1.0);
        const int inset = 4;
        return entryEdge switch
        {
            ScreenEdge.Left => (inset, Math.Clamp((int)Math.Round(frac * (h - 1)), inset, h - 1 - inset)),
            ScreenEdge.Right => (w - 1 - inset, Math.Clamp((int)Math.Round(frac * (h - 1)), inset, h - 1 - inset)),
            ScreenEdge.Top => (Math.Clamp((int)Math.Round(frac * (w - 1)), inset, w - 1 - inset), inset),
            ScreenEdge.Bottom => (Math.Clamp((int)Math.Round(frac * (w - 1)), inset, w - 1 - inset), h - 1 - inset),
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
