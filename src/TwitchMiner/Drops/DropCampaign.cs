using System.Globalization;
using System.Text.Json.Nodes;
using TwitchMiner.Mining;

namespace TwitchMiner.Drops;

public sealed record AllowedChannel(string Id, string Login);

public sealed class TimedDrop
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required int RequiredMinutes { get; init; }
    public required DateTimeOffset StartAt { get; init; }
    public required DateTimeOffset EndAt { get; init; }
    public required IReadOnlyList<string> PreconditionIds { get; init; }
    public required IReadOnlyList<string> BenefitIds { get; init; }

    public int CurrentMinutes { get; set; }
    public bool IsClaimed { get; set; }
    public string? InstanceId { get; set; }

    public bool IsActiveNow(DateTimeOffset now) => StartAt <= now && now < EndAt;
}

/// <summary>A drops campaign with its drops and this account's progress.</summary>
public sealed class DropCampaign
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required GameInfo Game { get; init; }
    public string? GameSlug { get; init; }
    public required DateTimeOffset StartAt { get; init; }
    public required DateTimeOffset EndAt { get; init; }
    public required bool IsAccountLinked { get; init; }
    public string? AccountLinkUrl { get; init; }
    /// <summary>Empty = any channel streaming the game with drops enabled counts.</summary>
    public required IReadOnlyList<AllowedChannel> AllowedChannels { get; init; }
    public required IReadOnlyList<TimedDrop> Drops { get; init; }

    public bool IsActiveNow(DateTimeOffset now) => StartAt <= now && now < EndAt;

    /// <summary>Drops that can still progress now: not claimed, in their window, preconditions claimed.</summary>
    public IEnumerable<TimedDrop> EarnableDrops(DateTimeOffset now)
    {
        var claimed = Drops.Where(d => d.IsClaimed).Select(d => d.Id).ToHashSet();
        return Drops.Where(d => !d.IsClaimed
                                && d.RequiredMinutes > 0
                                && d.IsActiveNow(now)
                                && d.PreconditionIds.All(claimed.Contains));
    }

    public bool CanEarn(DateTimeOffset now, bool requireLinked) =>
        IsActiveNow(now) && (IsAccountLinked || !requireLinked) && EarnableDrops(now).Any();

    /// <summary>Minutes left on the drop closest to completion.</summary>
    public int MinutesToNextDrop(DateTimeOffset now) =>
        EarnableDrops(now).Select(d => Math.Max(0, d.RequiredMinutes - d.CurrentMinutes)).DefaultIfEmpty(int.MaxValue).Min();

    public bool AllowsChannel(string channelId) =>
        AllowedChannels.Count == 0 || AllowedChannels.Any(c => c.Id == channelId);

    public override string ToString() => $"{Game.DisplayName}: {Name}";

    /// <summary>Builds a campaign from a DropCampaignDetails "dropCampaign" node.</summary>
    public static DropCampaign? Parse(JsonNode node)
    {
        var id = Str(node["id"]);
        var game = node["game"];
        if (id is null || game is null)
            return null;

        var allow = node["allow"];
        var allowed = new List<AllowedChannel>();
        if (allow?["channels"] is JsonArray channels && (allow["isEnabled"]?.GetValue<bool>() ?? true))
            foreach (var c in channels)
                if (Str(c?["id"]) is { } cid)
                    allowed.Add(new AllowedChannel(cid, (Str(c?["name"]) ?? Str(c?["login"]) ?? "").ToLowerInvariant()));

        var drops = new List<TimedDrop>();
        if (node["timeBasedDrops"] is JsonArray timeBased)
        {
            foreach (var d in timeBased)
            {
                if (d is null || Str(d["id"]) is not { } dropId)
                    continue;
                var benefits = d["benefitEdges"] is JsonArray edges
                    ? edges.Select(e => Str(e?["benefit"]?["id"])).OfType<string>().ToList()
                    : [];
                var benefitNames = d["benefitEdges"] is JsonArray edges2
                    ? edges2.Select(e => Str(e?["benefit"]?["name"])).OfType<string>().Distinct().ToList()
                    : [];
                var preconditions = d["preconditionDrops"] is JsonArray pre
                    ? pre.Select(p => Str(p?["id"])).OfType<string>().ToList()
                    : [];
                var drop = new TimedDrop
                {
                    Id = dropId,
                    Name = benefitNames.Count > 0 ? string.Join(", ", benefitNames) : Str(d["name"]) ?? "?",
                    RequiredMinutes = d["requiredMinutesWatched"]?.GetValue<int>() ?? 0,
                    StartAt = Date(d["startAt"]) ?? DateTimeOffset.MinValue,
                    EndAt = Date(d["endAt"]) ?? DateTimeOffset.MaxValue,
                    PreconditionIds = preconditions,
                    BenefitIds = benefits,
                };
                ApplySelf(drop, d["self"]);
                drops.Add(drop);
            }
        }

        return new DropCampaign
        {
            Id = id,
            Name = Str(node["name"]) ?? "?",
            Game = new GameInfo(Str(game["id"]) ?? "", Str(game["name"]) ?? "", Str(game["displayName"]) ?? Str(game["name"]) ?? ""),
            GameSlug = Str(game["slug"]),
            StartAt = Date(node["startAt"]) ?? DateTimeOffset.MinValue,
            EndAt = Date(node["endAt"]) ?? DateTimeOffset.MaxValue,
            IsAccountLinked = node["self"]?["isAccountConnected"]?.GetValue<bool>() ?? false,
            AccountLinkUrl = Str(node["accountLinkURL"]),
            AllowedChannels = allowed,
            Drops = drops,
        };
    }

    /// <summary>Applies progress from an inventory (or details) "self" node.</summary>
    public static void ApplySelf(TimedDrop drop, JsonNode? self)
    {
        if (self is null)
            return;
        drop.CurrentMinutes = self["currentMinutesWatched"]?.GetValue<int>() ?? drop.CurrentMinutes;
        drop.IsClaimed = self["isClaimed"]?.GetValue<bool>() ?? drop.IsClaimed;
        drop.InstanceId = Str(self["dropInstanceID"]) ?? drop.InstanceId;
    }

    internal static string? Str(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    internal static DateTimeOffset? Date(JsonNode? node) =>
        Str(node) is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;
}
