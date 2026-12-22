using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using TimeMeet.Application.Meetings;
using TimeMeet.Domain.Entities;
using TimeMeet.Domain.Enums;
using TimeMeet.Infrastructure.Data;

namespace TimeMeet.Infrastructure.Meetings;

public sealed class IntervalAnalysisService : IIntervalAnalysisService
{
    private readonly IDbContextFactory<TimeMeetDbContext> dbContextFactory;
    private readonly IMemoryCache? memoryCache;

    public IntervalAnalysisService(IDbContextFactory<TimeMeetDbContext> dbContextFactory, IMemoryCache? memoryCache = null)
    {
        this.dbContextFactory = dbContextFactory;
        this.memoryCache = memoryCache;
    }

    public async Task<IReadOnlyCollection<IntervalAnalysis>> AnalyzeIntervalsAsync(
        string shortCode,
        CancellationToken cancellationToken = default)
    {
        await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var cacheKey = MeetingAnalysisCache.IntervalKey(shortCode);
        if (memoryCache?.TryGetValue(cacheKey, out IReadOnlyCollection<IntervalAnalysis>? cachedAnalysis) == true && cachedAnalysis is not null)
        {
            if (await dbContext.Meetings.AnyAsync(x => x.ShortCode == shortCode, cancellationToken))
                return cachedAnalysis;

            memoryCache.Remove(cacheKey);
            throw new ArgumentException("Встреча не найдена.", nameof(shortCode));
        }

        var meeting = await dbContext.Meetings
            .Include(x => x.GridCells)
            .ThenInclude(x => x.Availabilities)
            .Include(x => x.Participants)
            .ThenInclude(x => x.Availabilities)
            .SingleOrDefaultAsync(x => x.ShortCode == shortCode, cancellationToken)
            ?? throw new ArgumentException("Встреча не найдена.", nameof(shortCode));

        var voted = meeting.Participants
            .Where(x => x.HasNoSuitableTime || x.Availabilities.Count > 0)
            .ToArray();
        if (voted.Length == 0)
        {
            IReadOnlyCollection<IntervalAnalysis> emptyResult = [];
            memoryCache?.Set(cacheKey, emptyResult, MeetingAnalysisCache.EntryOptions());
            return emptyResult;
        }

        var cells = meeting.GridCells.OrderBy(x => x.StartTime).ToArray();
        var commonIntervals = new List<(GridCell Start, GridCell End)>();
        GridCell? commonStart = null;
        GridCell? commonEnd = null;

        foreach (var cell in cells)
        {
            var isCommonlyAvailable = voted.All(participant =>
                participant.Availabilities.Any(x => x.GridCellId == cell.Id && x.Status == AvailabilityStatus.Available));
            if (isCommonlyAvailable)
            {
                commonStart ??= cell;
                commonEnd = cell;
            }
            else if (commonStart is not null)
            {
                commonIntervals.Add((commonStart, commonEnd!));
                commonStart = null;
                commonEnd = null;
            }
        }

        if (commonStart is not null)
            commonIntervals.Add((commonStart, commonEnd!));

        var alternativeIntervals = BuildAlternativeIntervals(cells, voted);
        var commonResults = commonIntervals
            .Select(interval => BuildIntervalAnalysis(interval.Start, interval.End, cells, voted, true));
        var alternativeResults = alternativeIntervals
            .Select(interval => BuildIntervalAnalysis(interval.Start, interval.End, cells, voted))
            .Where(x => x.CannotCount == 0)
            .Where(x => !commonIntervals.Any(common => common.Start.StartTime == x.StartTime && common.End.EndTime == x.EndTime));

        var result = commonResults
            .Concat(alternativeResults)
            .Where(x => x.AvailableCount > 0 || x.IfNeededCount > 0)
            .Select(x => new { Analysis = x, Group = GetIntervalGroup(x) })
            .OrderByDescending(x => x.Analysis.Duration)
            .ThenBy(x => x.Analysis.IsCommonAvailability ? 0 : 1)
            .ThenBy(x => x.Group)
            .ThenBy(x => x.Group == 1 ? 0 : x.Analysis.IfNeededCount)
            .ThenBy(x => x.Group is 3 or 4 ? x.Analysis.CannotCount : 0)
            .ThenBy(x => x.Analysis.StartTime)
            .Select(x => x.Analysis)
            .ToArray();

        memoryCache?.Set(cacheKey, result, MeetingAnalysisCache.EntryOptions());
        return result;
    }

    private static IReadOnlyCollection<(GridCell Start, GridCell End)> BuildAlternativeIntervals(
        IReadOnlyCollection<GridCell> cells,
        IReadOnlyCollection<Participant> voted)
    {
        var intervals = new List<(GridCell Start, GridCell End)>();
        GridCell? start = null;
        GridCell? end = null;
        string? activeParticipants = null;

        void CompleteInterval()
        {
            if (start is not null)
                intervals.Add((start, end!));
            start = null;
            end = null;
            activeParticipants = null;
        }

        foreach (var cell in cells.OrderBy(x => x.StartTime))
        {
            var currentActiveParticipants = string.Join(",", voted.Select(participant =>
                participant.Availabilities.Any(x =>
                    x.GridCellId == cell.Id && x.Status is AvailabilityStatus.Available or AvailabilityStatus.IfNeeded)
                    ? "1"
                    : "0"));

            if (currentActiveParticipants.All(value => value == '0'))
            {
                CompleteInterval();
                continue;
            }

            if (start is not null && activeParticipants == currentActiveParticipants && end!.EndTime == cell.StartTime)
            {
                end = cell;
                continue;
            }

            CompleteInterval();
            start = cell;
            end = cell;
            activeParticipants = currentActiveParticipants;
        }

        CompleteInterval();
        return intervals;
    }

    private static IntervalAnalysis BuildIntervalAnalysis(
        GridCell start,
        GridCell end,
        IReadOnlyCollection<GridCell> allCells,
        IReadOnlyCollection<Participant> voted,
        bool isCommonAvailability = false)
    {
        var cells = allCells.Where(x => x.StartTime >= start.StartTime && x.EndTime <= end.EndTime).ToArray();
        var available = new List<string>();
        var ifNeeded = new List<string>();
        var cannot = new List<string>();
        var breakdown = new List<ParticipantBreakdown>();

        foreach (var participant in voted)
        {
            var segments = new List<(string Status, DateTimeOffset From, DateTimeOffset To)>();
            foreach (var cell in cells)
            {
                var answer = participant.Availabilities.FirstOrDefault(x => x.GridCellId == cell.Id);
                var status = answer?.Status switch
                {
                    AvailabilityStatus.Available => "Available",
                    AvailabilityStatus.IfNeeded => "IfNeeded",
                    _ => "Cannot"
                };

                if (segments.Count > 0 && segments[^1].Status == status && segments[^1].To == cell.StartTime)
                {
                    var previous = segments[^1];
                    segments[^1] = (previous.Status, previous.From, cell.EndTime);
                }
                else
                {
                    segments.Add((status, cell.StartTime, cell.EndTime));
                }
            }

            var worstStatus = segments.Any(x => x.Status == "Cannot")
                ? "Cannot"
                : segments.Any(x => x.Status == "IfNeeded") ? "IfNeeded" : "Available";
            if (worstStatus == "Available") available.Add(participant.DisplayName);
            else if (worstStatus == "IfNeeded") ifNeeded.Add(participant.DisplayName);
            else cannot.Add(participant.DisplayName);

            breakdown.AddRange(segments.Select(x => new ParticipantBreakdown(participant.DisplayName, x.Status, x.From, x.To)));
        }

        return new IntervalAnalysis(
            start.StartTime,
            end.EndTime,
            end.EndTime - start.StartTime,
            available,
            ifNeeded,
            cannot,
            available.Count,
            ifNeeded.Count,
            cannot.Count,
            breakdown,
            isCommonAvailability);
    }

    private static int GetIntervalGroup(IntervalAnalysis analysis) =>
        analysis.CannotCount == 0
            ? (analysis.IfNeededCount == 0 ? 1 : 2)
            : (analysis.AvailableCount > 0 ? 3 : 4);
}
