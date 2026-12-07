using clib.TaskSystem;
using Dalamud.Game.ClientState.Objects.SubKinds;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using System.Numerics;

namespace AutoHook.Tasks;

public sealed class AutoOceanFish(uint zoneIndex) : TaskBase {
    public uint ZoneIndex { get; } = zoneIndex;
    private static readonly Random Rng = new();

    internal static readonly FishingSpotRegion[] ValidFishingRegions = [
        new("Left A", 7f, 7.25f, 6.711f, -12f, -4f),
        new("Left B", 7f, 7.25f, 6.711f, -2f, 3f),
        new("Right", -7.25f, -7f, 6.711f, -11f, 3.5f),
    ];

    private static WorldState Ws => WorldState.Get();

    protected override Task Execute() => RunZone(this, ZoneIndex);

    // shared with OceanTripTask, which runs the on-board part itself instead of handing off to a separate task
    public static async Task RunZone(TaskBase host, uint zoneIndex) {
        using var scope = host.BeginScope(nameof(AutoOceanFish));
        var walk = zoneIndex == 0 && (host is OceanTripTask || Configuration.C.AOF_WalkToRailing);

        if (walk) {
            host.Status = "Walking to railing";
            await WalkToRailing(host);
            if (ShouldCancelMovement())
                return;
        }

        host.Status = "Starting fishing";
        await host.WaitUntil(() => WorldState.Get().Fishing.CanFish, "WaitForCanFish", checkFrequency: 50);
        FishingSessionManager.Get().StartFishing();
    }

    // https://github.com/Knightmore/Henchman/blob/4aa8cf33b6164536acca81afefa0df5da6740e89/Henchman/Features/OnABoat/OnABoat.cs#L120
    internal static Vector3 GetFishingPosition() {
        if (Rng.Next(2) == 0)
            return ValidFishingRegions[Rng.Next(2)].Sample(Rng);
        return ValidFishingRegions[2].Sample(Rng);
    }

    private static async Task WalkToRailing(TaskBase host) {
        using var scope = host.BeginScope(nameof(WalkToRailing));
        var position = GetFishingPosition();
        var rotation = position.X > 0 ? 1.5f : -1.5f;
        await host.MoveToDirectly(position, () => Player.DistanceTo(position) < 0.25f || ShouldCancelMovement());
        await PushToRailing(host);
        unsafe {
            IObjectTable.Get().LocalPlayer?.Character->SetRotation(rotation);
        }
        await AvoidStacking(host, rotation);
    }

    private static async Task PushToRailing(TaskBase host) {
        using var scope = host.BeginScope(nameof(PushToRailing));
        if (ShouldCancelMovement())
            return;

        var start = Player.Position;
        await MoveUntilBlocked(host, start with { X = start.X + MathF.Sign(start.X) * 3f });
    }

    private static async Task MoveUntilBlocked(TaskBase host, Vector3 target) {
        var startedAt = DateTime.Now;
        var lastPos = Player.Position;
        var lastProgressAt = startedAt;

        await host.MoveToDirectly(target, () => {
            if (ShouldCancelMovement() || Player.DistanceTo(target) < 0.1f)
                return true;
            var now = DateTime.Now;
            if (now - startedAt > TimeSpan.FromSeconds(1.5)) // timeout after this regardless
                return true;
            var pos = Player.Position;
            if (Vector3.Distance(pos, lastPos) > 0.02f) { // might need tweaking
                lastPos = pos;
                lastProgressAt = now;
                return false;
            }
            return now - lastProgressAt > TimeSpan.FromMilliseconds(250); // stuck window
        });
    }

    private const float MinFishingSpotDistance = 0.6f;
    private const float NudgeStepDistance = 1.2f;
    private static async Task AvoidStacking(TaskBase host, float rotation, int maxAttempts = 3) {
        using var scope = host.BeginScope(nameof(AvoidStacking));
        for (var attempt = 0; attempt < maxAttempts; attempt++) {
            var blockers = IObjectTable.Get().OfType<IPlayerCharacter>().Where(x => x.EntityId != Player.Object?.GameObjectId).Where(x => Vector3.Distance(Player.Position, x.Position) < MinFishingSpotDistance).ToList();
            if (blockers.Count == 0) return;

            // slide along the railing rather than away from it
            var centroid = blockers.Aggregate(Vector3.Zero, (sum, x) => sum + x.Position) / blockers.Count;
            var awayZ = Player.Position.Z - centroid.Z;
            var dir = MathF.Abs(awayZ) < 0.05f ? (Rng.Next(2) == 0 ? -1f : 1f) : MathF.Sign(awayZ);

            var onLeft = Player.Position.X > 0;
            var step = Player.Position with { Z = Player.Position.Z + dir * NudgeStepDistance };
            ClampToValidFishingRegions(ref step, onLeft);
            step.X = Player.Position.X; // keep our railing depth, only the Z clamp matters here

            await MoveUntilBlocked(host, step);
            await PushToRailing(host);
            unsafe {
                IObjectTable.Get().LocalPlayer?.Character->SetRotation(rotation);
            }
        }
    }

    private static void ClampToValidFishingRegions(ref Vector3 step, bool onLeft) {
        var regions = onLeft ? [.. ValidFishingRegions.Where(r => r.MinX > 0)] : ValidFishingRegions.Where(r => r.MaxX < 0).ToArray();
        if (regions.Length == 0)
            return;

        step.X = Math.Clamp(step.X, regions.Min(r => r.MinX), regions.Max(r => r.MaxX));

        var z = step.Z;
        var nearest = regions.MinBy(r => {
            if (z < r.MinZ) return r.MinZ - z;
            if (z > r.MaxZ) return z - r.MaxZ;
            return 0f;
        });
        step.Z = Math.Clamp(z, nearest.MinZ, nearest.MaxZ);
    }

    private static bool ShouldCancelMovement()
        => !Configuration.C.PluginEnabled || Ws.Fishing.FishingState is not FishingState.None || Ws.OceanFishing.TimeLeftInZone != 0 && Ws.OceanFishing.TimeLeftInZone < Ws.OceanFishing.ZoneTimeMax - 5;
}

internal readonly record struct FishingSpotRegion(string Name, float MinX, float MaxX, float Y, float MinZ, float MaxZ) {
    public Vector3 Sample(Random rng) => new(MinX + rng.NextSingle() * (MaxX - MinX), Y, MinZ + rng.NextSingle() * (MaxZ - MinZ));

    public bool ContainsXZ(Vector3 pos, float margin = 0f)
        => pos.X >= MinX - margin && pos.X <= MaxX + margin && pos.Z >= MinZ - margin && pos.Z <= MaxZ + margin;

    public Vector3 Centroid => new((MinX + MaxX) * 0.5f, Y, (MinZ + MaxZ) * 0.5f);

    public Vector3[] Corners => [
        new(MinX, Y, MinZ),
        new(MaxX, Y, MinZ),
        new(MaxX, Y, MaxZ),
        new(MinX, Y, MaxZ),
    ];
}
