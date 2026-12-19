using System.ComponentModel.DataAnnotations;

namespace F1Game.Core.Contracts;

/// <summary>Shared between F1Game.Api (which serves these) and F1Game.Web (which reads them).</summary>
public sealed record TrackSummary(string Slug, string Name, string Country, string Thumbnail, int Layouts, int Seasons, int FirstSeason, int LastSeason);

public sealed record TrackDetail(string Slug, string Name, string Country, int? LengthM, int? AltitudeM, IReadOnlyList<LayoutInfo> Layouts);

/// <param name="Path">Layout drawing, aligned to the newest layout, in a 500 x 500 box.</param>
public sealed record LayoutInfo(string Id, int Index, string SeasonsText, IReadOnlyList<int> Seasons, string Path);

public sealed record CreateRoomRequest(
    [property: Required, StringLength(60)] string TrackSlug,
    [property: Required, StringLength(80)] string LayoutId,
    [property: Range(1950, 2100)] int SeasonYear,
    [property: Range(1, 60)] int LapCount,
    [property: Range(1, 20)] int MaxHumans,
    bool AllowBots,
    [property: Required, AllowedValues("ArcadeSim", "Arcade")] string PhysicsPreset,
    [property: Required, StringLength(64, MinimumLength = 16)] string HostToken,
    [property: Required, StringLength(16, MinimumLength = 1)] string Nickname);

public sealed record CreateRoomResponse(string Code, string LobbyPath);

public sealed record GridDriverInfo(int Slot, string Code, string Name, string Team, string TeamColor, int Number, int? FromSeason);

public sealed record RoomInfo(
    string Code, string Phase, Guid RaceId, string TrackSlug, string TrackName, string LayoutId, string LayoutSeasons,
    string LayoutPath, int Season, string RaceName, string? GridNote, int LapCount, int MaxHumans, bool AllowBots,
    string PhysicsPreset, string MeshHash, double LengthM, IReadOnlyList<GridDriverInfo> Grid);

public sealed record ResultEntry(
    int Position, int Slot, string Code, string Name, string Team, string TeamColor, int Number, string Kind, string? Nickname,
    int Laps, long? TotalMs, long? GapMs, int? BestLapMs, int? BestLapNumber, int PenaltySeconds, int Warnings, string Status, int? FromSeason);

public sealed record RaceResultInfo(
    Guid Id, string RoomCode, string TrackSlug, string TrackName, string LayoutId, string LayoutSeasons, string LayoutPath,
    int Season, string RaceName, string? GridNote, int LapCount, string PhysicsPreset, double LengthM,
    DateTime FinishedUtc, IReadOnlyList<ResultEntry> Entries);
