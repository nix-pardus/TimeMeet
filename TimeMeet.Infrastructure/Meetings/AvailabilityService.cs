using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using TimeMeet.Application.Meetings;
using TimeMeet.Domain.Entities;
using TimeMeet.Domain.Enums;
using TimeMeet.Infrastructure.Data;

namespace TimeMeet.Infrastructure.Meetings;

public sealed class AvailabilityService : IAvailabilityService
{
    private readonly IDbContextFactory<TimeMeetDbContext> dbContextFactory;
    private readonly IMemoryCache? memoryCache;

    public AvailabilityService(IDbContextFactory<TimeMeetDbContext> dbContextFactory, IMemoryCache? memoryCache = null)
    {
        this.dbContextFactory = dbContextFactory;
        this.memoryCache = memoryCache;
    }

    public async Task SaveAvailabilityAsync(
        string shortCode,
        string participantToken,
        IReadOnlyCollection<AvailabilitySelection> selections,
        CancellationToken cancellationToken = default)
    {
        await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var meeting = await dbContext.Meetings
            .Include(x => x.GridCells)
            .SingleOrDefaultAsync(x => x.ShortCode == shortCode, cancellationToken)
            ?? throw new ArgumentException("Встреча не найдена.", nameof(shortCode));

        ValidateVotingIsOpen(meeting);

        var participant = await dbContext.Participants
            .Include(x => x.Availabilities)
            .SingleOrDefaultAsync(x => x.MeetingId == meeting.Id && x.ParticipantToken == participantToken, cancellationToken)
            ?? throw new UnauthorizedAccessException("Участник не найден.");

        if (participant.HasNoSuitableTime)
            throw new InvalidOperationException("Участник отметил, что ему не подходит ни одно время.");

        var targetIds = meeting.GridCells.Select(x => x.Id).ToHashSet();
        if (selections.Any(x => !targetIds.Contains(x.TargetId)) ||
            selections.GroupBy(x => x.TargetId).Any(x => x.Count() > 1) ||
            selections.Any(x => !Enum.IsDefined(x.Status)))
        {
            throw new ArgumentException("Некорректные отметки доступности.", nameof(selections));
        }

        dbContext.Availabilities.RemoveRange(participant.Availabilities);
        var now = DateTimeOffset.UtcNow;
        dbContext.Availabilities.AddRange(selections.Select(x => new Availability
        {
            Id = Guid.NewGuid(),
            ParticipantId = participant.Id,
            GridCellId = x.TargetId,
            Status = x.Status,
            CreatedAt = now,
            UpdatedAt = now
        }));

        participant.UpdatedAt = now;
        await dbContext.SaveChangesAsync(cancellationToken);
        MeetingAnalysisCache.Invalidate(memoryCache, shortCode);
    }

    public async Task SetNoSuitableTimeAsync(
        string shortCode,
        string participantToken,
        bool value,
        CancellationToken cancellationToken = default)
    {
        await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var meeting = await dbContext.Meetings.SingleOrDefaultAsync(x => x.ShortCode == shortCode, cancellationToken)
            ?? throw new ArgumentException("Встреча не найдена.", nameof(shortCode));

        ValidateVotingIsOpen(meeting);

        var participant = await dbContext.Participants
            .Include(x => x.Availabilities)
            .SingleOrDefaultAsync(x => x.MeetingId == meeting.Id && x.ParticipantToken == participantToken, cancellationToken)
            ?? throw new UnauthorizedAccessException("Участник не найден.");

        participant.HasNoSuitableTime = value;
        participant.UpdatedAt = DateTimeOffset.UtcNow;
        if (value)
            dbContext.Availabilities.RemoveRange(participant.Availabilities);

        await dbContext.SaveChangesAsync(cancellationToken);
        MeetingAnalysisCache.Invalidate(memoryCache, shortCode);
    }

    public async Task<IReadOnlyCollection<GridCellAnalysis>> AnalyzeAvailabilityAsync(
        string shortCode,
        string ownerToken,
        CancellationToken cancellationToken = default)
    {
        await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var meetingId = await dbContext.Meetings
            .Where(x => x.ShortCode == shortCode && x.OwnerToken == ownerToken)
            .Select(x => (Guid?)x.Id)
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new UnauthorizedAccessException("Доступ к встрече запрещён.");

        var cacheKey = MeetingAnalysisCache.HeatmapKey(shortCode);
        if (memoryCache?.TryGetValue(cacheKey, out IReadOnlyCollection<GridCellAnalysis>? cachedAnalysis) == true && cachedAnalysis is not null)
            return cachedAnalysis;

        var meeting = await dbContext.Meetings
            .Include(x => x.GridCells)
            .ThenInclude(x => x.Availabilities)
            .ThenInclude(x => x.Participant)
            .Include(x => x.Participants)
            .ThenInclude(x => x.Availabilities)
            .SingleOrDefaultAsync(x => x.Id == meetingId, cancellationToken)
            ?? throw new UnauthorizedAccessException("Доступ к встрече запрещён.");

        var voted = meeting.Participants
            .Where(x => x.HasNoSuitableTime || x.Availabilities.Count != 0)
            .ToArray();

        var result = meeting.GridCells
            .OrderBy(x => x.StartTime)
            .Select(cell =>
            {
                var available = cell.Availabilities.Where(x => x.Status == AvailabilityStatus.Available).ToArray();
                var needed = cell.Availabilities.Where(x => x.Status == AvailabilityStatus.IfNeeded).ToArray();
                var availableIds = available.Select(x => x.ParticipantId).ToHashSet();
                var neededIds = needed.Select(x => x.ParticipantId).ToHashSet();
                var cannot = voted.Where(x => !availableIds.Contains(x.Id) && !neededIds.Contains(x.Id)).ToArray();

                return new GridCellAnalysis(cell, available.Length, needed.Length, cannot.Length,
                    available.Length * 100 + needed.Length * 20 - cannot.Length * 100,
                    available.Select(x => x.Participant.DisplayName).ToArray(),
                    needed.Select(x => x.Participant.DisplayName).ToArray(),
                    cannot.Select(x => x.DisplayName).ToArray());
            })
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Cell.StartTime)
            .ToArray();

        memoryCache?.Set(cacheKey, result, MeetingAnalysisCache.EntryOptions());
        return result;
    }

    private static void ValidateVotingIsOpen(Meeting meeting)
    {
        if (meeting.Status != MeetingStatus.Active)
            throw new InvalidOperationException("Голосование закрыто.");
    }
}
