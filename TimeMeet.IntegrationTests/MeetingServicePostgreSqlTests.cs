using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Testcontainers.PostgreSql;
using TimeMeet.Application.Meetings;
using TimeMeet.Domain.Enums;
using TimeMeet.Infrastructure.Data;
using TimeMeet.Infrastructure.Meetings;

namespace TimeMeet.IntegrationTests;

public sealed class MeetingServicePostgreSqlTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer container = new PostgreSqlBuilder()
        .WithDatabase("timemeet_tests")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    private IDbContextFactory<TimeMeetDbContext> dbContextFactory = null!;
    private IAvailabilityService availabilityService = null!;
    private IIntervalAnalysisService intervalAnalysisService = null!;

    public async Task InitializeAsync()
    {
        await container.StartAsync();

        var options = new DbContextOptionsBuilder<TimeMeetDbContext>()
            .UseNpgsql(container.GetConnectionString())
            .Options;

        dbContextFactory = new TestDbContextFactory(options);
        availabilityService = new AvailabilityService(dbContextFactory);
        intervalAnalysisService = new IntervalAnalysisService(dbContextFactory);
        await using var dbContext = await dbContextFactory.CreateDbContextAsync();
        await dbContext.Database.MigrateAsync();
    }

    public Task DisposeAsync() => container.DisposeAsync().AsTask();

    [Fact]
    public async Task CreateMeeting_CreatesFullGridAndOrganizerParticipant()
    {
        var service = new MeetingService(dbContextFactory);
        var tomorrow = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(1));

        var result = await service.CreateAsync(new CreateMeetingRequest
        {
            Title = "Интеграционная встреча",
            OrganizerName = "Организатор",
            TimeZone = "Europe/Moscow",
            GridStartDate = tomorrow,
            GridEndDate = tomorrow,
            GridStepMinutes = 60
        });

        await using var dbContext = await dbContextFactory.CreateDbContextAsync();
        var meeting = await dbContext.Meetings
            .Include(x => x.GridCells)
            .Include(x => x.Participants)
            .SingleAsync(x => x.Id == result.Meeting.Id);

        Assert.Equal(24, meeting.GridCells.Count);
        Assert.Contains(meeting.Participants, x =>
            x.IsOrganizer && x.DisplayName == "Организатор" &&
            x.ParticipantToken == result.OrganizerParticipantToken);
        Assert.Equal(result.OwnerToken, meeting.OwnerToken);
    }

    [Fact]
    public async Task Access_ValidOwnerTokenReturnsMeeting_InvalidTokenDoesNot()
    {
        var service = new MeetingService(dbContextFactory);
        var date = new DateOnly(2027, 2, 1);
        var created = await service.CreateAsync(CreateRequest(date, date, "Europe/Moscow", 60));

        var authorized = await service.GetForOwnerAsync(created.Meeting.ShortCode, created.OwnerToken);
        var unauthorized = await service.GetForOwnerAsync(created.Meeting.ShortCode, "invalid-owner-token");

        Assert.NotNull(authorized);
        Assert.Equal(created.Meeting.Id, authorized.Id);
        Assert.Null(unauthorized);
    }

    [Fact]
    public async Task Access_ValidParticipantTokenReturnsParticipant_InvalidTokenDoesNot()
    {
        var service = new MeetingService(dbContextFactory);
        var date = new DateOnly(2027, 2, 2);
        var created = await service.CreateAsync(CreateRequest(date, date, "Europe/Moscow", 60));

        var authorized = await service.GetForParticipantAsync(
            created.Meeting.ShortCode,
            created.OrganizerParticipantToken);
        var unauthorized = await service.GetForParticipantAsync(
            created.Meeting.ShortCode,
            "invalid-participant-token");

        Assert.NotNull(authorized?.Participant);
        Assert.Equal(created.OrganizerParticipantToken, authorized.Participant.ParticipantToken);
        Assert.Null(unauthorized?.Participant);
    }

    [Fact]
    public async Task Access_OrganizerCanRestoreParticipantAccessWithOwnerPassword()
    {
        var service = new MeetingService(dbContextFactory);
        var date = new DateOnly(2027, 2, 3);
        var created = await service.CreateAsync(new CreateMeetingRequest
        {
            Title = "Встреча с паролем",
            OrganizerName = "Организатор",
            OrganizerPassword = "owner-password",
            TimeZone = "Europe/Moscow",
            GridStartDate = date,
            GridEndDate = date,
            GridStepMinutes = 60
        });

        var restored = await service.AuthenticateParticipantAsync(
            created.Meeting.ShortCode,
            "Организатор",
            "owner-password");

        Assert.True(restored.Participant.IsOrganizer);
        Assert.Equal(created.OrganizerParticipantToken, restored.ParticipantToken);
    }

    [Fact]
    public async Task CreateParticipant_RejectsDuplicateNameWithinMeeting()
    {
        var service = new MeetingService(dbContextFactory);
        var date = new DateOnly(2027, 2, 4);
        var created = await service.CreateAsync(CreateRequest(date, date, "Europe/Moscow", 60));

        await service.CreateParticipantAsync(created.Meeting.ShortCode, "Участник", "Europe/Moscow");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateParticipantAsync(created.Meeting.ShortCode, " УЧАСТНИК ", "Europe/Moscow"));

        Assert.Equal("Это имя уже используется. Добавьте фамилию или инициал.", exception.Message);
    }

    [Fact]
    public async Task CreateParticipant_RejectsParticipantCellProductAboveLimit()
    {
        var service = new MeetingService(dbContextFactory);
        var start = new DateOnly(2027, 2, 5);
        var created = await service.CreateAsync(CreateRequest(start, start.AddDays(41), "Europe/Moscow", 60));

        for (var index = 1; index <= 48; index++)
            await service.CreateParticipantAsync(created.Meeting.ShortCode, $"Участник {index}", "Europe/Moscow");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateParticipantAsync(created.Meeting.ShortCode, "Участник 49", "Europe/Moscow"));

        Assert.Contains("лимит объёма голосования", exception.Message);
    }

    [Fact]
    public async Task AnalysisCache_IsInvalidatedWhenVotingChanges()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = new MeetingService(dbContextFactory);
        var cachedAvailabilityService = new AvailabilityService(dbContextFactory, cache);
        var cachedIntervalAnalysisService = new IntervalAnalysisService(dbContextFactory, cache);
        var date = new DateOnly(2027, 2, 5);
        var created = await service.CreateAsync(CreateRequest(date, date, "Europe/Moscow", 60));
        var participant = await service.CreateParticipantAsync(created.Meeting.ShortCode, "Участник", "Europe/Moscow");
        var cell = created.Meeting.GridCells.First();
        var selection = new AvailabilitySelection(cell.Id, AvailabilityStatus.Available);

        await cachedAvailabilityService.SaveAvailabilityAsync(created.Meeting.ShortCode, created.OrganizerParticipantToken, [selection]);
        await cachedAvailabilityService.SaveAvailabilityAsync(created.Meeting.ShortCode, participant.ParticipantToken, [selection]);
        var cachedIntervals = await cachedIntervalAnalysisService.AnalyzeIntervalsAsync(created.Meeting.ShortCode);
        Assert.NotEmpty(cachedIntervals);
        Assert.Same(cachedIntervals, await cachedIntervalAnalysisService.AnalyzeIntervalsAsync(created.Meeting.ShortCode));
        var cachedHeatmap = await cachedAvailabilityService.AnalyzeAvailabilityAsync(created.Meeting.ShortCode, created.OwnerToken);
        Assert.Equal(2, Assert.Single(cachedHeatmap.Where(x => x.Cell.Id == cell.Id)).AvailableCount);
        Assert.Same(cachedHeatmap, await cachedAvailabilityService.AnalyzeAvailabilityAsync(created.Meeting.ShortCode, created.OwnerToken));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            cachedAvailabilityService.AnalyzeAvailabilityAsync(created.Meeting.ShortCode, "invalid-owner-token"));

        await cachedAvailabilityService.SetNoSuitableTimeAsync(created.Meeting.ShortCode, participant.ParticipantToken, true);

        Assert.Empty(await cachedIntervalAnalysisService.AnalyzeIntervalsAsync(created.Meeting.ShortCode));
        var refreshedHeatmap = await cachedAvailabilityService.AnalyzeAvailabilityAsync(created.Meeting.ShortCode, created.OwnerToken);
        var refreshedCell = Assert.Single(refreshedHeatmap.Where(x => x.Cell.Id == cell.Id));
        Assert.Equal(1, refreshedCell.AvailableCount);
        Assert.Equal(1, refreshedCell.CannotCount);
    }

    [Fact]
    public async Task AnalyzeIntervals_BuildsContinuousIntervalsAndIsPublic()
    {
        var service = new MeetingService(dbContextFactory);
        var date = new DateOnly(2027, 2, 6);
        var created = await service.CreateAsync(CreateRequest(date, date, "Europe/Moscow", 60));
        var participant = await service.CreateParticipantAsync(created.Meeting.ShortCode, "Участник", "Europe/Moscow");

        await availabilityService.SaveAvailabilityAsync(
            created.Meeting.ShortCode,
            created.OrganizerParticipantToken,
            [
                new AvailabilitySelection(created.Meeting.GridCells.ElementAt(10).Id, AvailabilityStatus.Available),
                new AvailabilitySelection(created.Meeting.GridCells.ElementAt(11).Id, AvailabilityStatus.Available),
                new AvailabilitySelection(created.Meeting.GridCells.ElementAt(12).Id, AvailabilityStatus.Available)]);
        await availabilityService.SaveAvailabilityAsync(
            created.Meeting.ShortCode,
            participant.ParticipantToken,
            [
                new AvailabilitySelection(created.Meeting.GridCells.ElementAt(10).Id, AvailabilityStatus.IfNeeded),
                new AvailabilitySelection(created.Meeting.GridCells.ElementAt(11).Id, AvailabilityStatus.IfNeeded),
                new AvailabilitySelection(created.Meeting.GridCells.ElementAt(12).Id, AvailabilityStatus.Available)]);

        var intervals = (await intervalAnalysisService.AnalyzeIntervalsAsync(created.Meeting.ShortCode)).ToArray();

        var interval = Assert.Single(intervals.Where(x => !x.IsCommonAvailability));
        Assert.Equal(created.Meeting.GridCells.ElementAt(10).StartTime, interval.StartTime);
        Assert.Equal(created.Meeting.GridCells.ElementAt(12).EndTime, interval.EndTime);
        Assert.Equal(1, interval.AvailableCount);
        Assert.Equal(1, interval.IfNeededCount);
        Assert.Equal(0, interval.CannotCount);
        Assert.Contains("Организатор", interval.AvailableNames);
        Assert.Contains("Участник", interval.IfNeededNames);
        Assert.Equal(3, interval.ParticipantBreakdown.Count);
    }

    [Fact]
    public async Task AnalyzeIntervals_ReturnsOnlyCommonAvailabilityWindow()
    {
        var service = new MeetingService(dbContextFactory);
        var date = new DateOnly(2027, 2, 6);
        var created = await service.CreateAsync(CreateRequest(date, date, "Europe/Moscow", 60));
        var participant = await service.CreateParticipantAsync(created.Meeting.ShortCode, "Участник", "Europe/Moscow");

        await availabilityService.SaveAvailabilityAsync(
            created.Meeting.ShortCode,
            created.OrganizerParticipantToken,
            [
                new AvailabilitySelection(created.Meeting.GridCells.ElementAt(0).Id, AvailabilityStatus.Available),
                new AvailabilitySelection(created.Meeting.GridCells.ElementAt(1).Id, AvailabilityStatus.Available)]);
        await availabilityService.SaveAvailabilityAsync(
            created.Meeting.ShortCode,
            participant.ParticipantToken,
            [
                new AvailabilitySelection(created.Meeting.GridCells.ElementAt(1).Id, AvailabilityStatus.Available)]);

        var intervals = (await intervalAnalysisService.AnalyzeIntervalsAsync(created.Meeting.ShortCode)).ToArray();

        var alternative = intervals.Where(x => !x.IsCommonAvailability).ToArray();
        Assert.Empty(alternative);

        var interval = Assert.Single(intervals.Where(x => x.IsCommonAvailability));
        Assert.Equal(created.Meeting.GridCells.ElementAt(1).StartTime, interval.StartTime);
        Assert.Equal(created.Meeting.GridCells.ElementAt(1).EndTime, interval.EndTime);
        Assert.Equal(2, interval.AvailableCount);
        Assert.Equal(0, interval.IfNeededCount);
        Assert.Equal(0, interval.CannotCount);
    }

    [Fact]
    public async Task AnalyzeIntervals_IncludesAlternativesWithIfNeededAvailability()
    {
        var service = new MeetingService(dbContextFactory);
        var timeZone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow");
        var startDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, timeZone)).AddDays(1);
        var endDate = startDate.AddDays(1);
        var created = await service.CreateAsync(CreateRequest(
            startDate,
            endDate,
            "Europe/Moscow",
            30));
        var second = await service.CreateParticipantAsync(created.Meeting.ShortCode, "Участник 2", "Europe/Moscow");
        var third = await service.CreateParticipantAsync(created.Meeting.ShortCode, "Участник 3", "Europe/Moscow");

        var cells = created.Meeting.GridCells.ToArray();

        static DateTime Local(DateOnly date, TimeSpan time) => date.ToDateTime(TimeOnly.FromTimeSpan(time));

        AvailabilitySelection[] Select(DateTime from, DateTime to, AvailabilityStatus status) =>
            cells
                .Where(cell =>
                {
                    var start = TimeZoneInfo.ConvertTime(cell.StartTime, timeZone).DateTime;
                    var end = TimeZoneInfo.ConvertTime(cell.EndTime, timeZone).DateTime;
                    return start >= from && end <= to;
                })
                .Select(cell => new AvailabilitySelection(cell.Id, status))
                .ToArray();

        await availabilityService.SaveAvailabilityAsync(
            created.Meeting.ShortCode,
            created.OrganizerParticipantToken,
            Select(Local(startDate, TimeSpan.FromHours(17)), Local(endDate, TimeSpan.FromHours(3)), AvailabilityStatus.Available)
                .Concat(Select(Local(endDate, TimeSpan.FromHours(17)), Local(endDate, TimeSpan.FromHours(23)), AvailabilityStatus.Available))
                .ToArray());
        await availabilityService.SaveAvailabilityAsync(
            created.Meeting.ShortCode,
            second.ParticipantToken,
            Select(Local(startDate, TimeSpan.FromHours(15)), Local(startDate, TimeSpan.FromHours(23)), AvailabilityStatus.Available)
                .Concat(Select(Local(endDate, TimeSpan.FromHours(16)), Local(endDate, TimeSpan.FromHours(22)), AvailabilityStatus.Available))
                .ToArray());
        await availabilityService.SaveAvailabilityAsync(
            created.Meeting.ShortCode,
            third.ParticipantToken,
            Select(Local(startDate, TimeSpan.FromHours(13)), Local(startDate, TimeSpan.FromHours(18)), AvailabilityStatus.Available)
                .Concat(Select(Local(startDate, TimeSpan.FromHours(18)), Local(startDate, TimeSpan.FromHours(20)), AvailabilityStatus.IfNeeded))
                .Concat(Select(Local(endDate, TimeSpan.FromHours(15.5)), Local(endDate, TimeSpan.FromHours(21)), AvailabilityStatus.IfNeeded))
                .ToArray());

        var intervals = (await intervalAnalysisService.AnalyzeIntervalsAsync(created.Meeting.ShortCode)).ToArray();

        Assert.Contains(intervals, interval =>
            !interval.IsCommonAvailability &&
            interval.IfNeededCount > 0 &&
            interval.StartTime < interval.EndTime);
    }

    [Fact]
    public async Task CreateMeeting_GeneratesExpectedCellsOnDstDays()
    {
        var springDstDay = new DateOnly(2027, 3, 28);
        var fallDstDay = new DateOnly(2027, 10, 31);
        var service = new MeetingService(dbContextFactory);

        var spring = await service.CreateAsync(CreateRequest(springDstDay, springDstDay, "Europe/Berlin", 15));
        var fall = await service.CreateAsync(CreateRequest(fallDstDay, fallDstDay, "Europe/Berlin", 15));

        Assert.Equal(92, spring.Meeting.GridCells.Count);
        Assert.Equal(100, fall.Meeting.GridCells.Count);
    }

    [Fact]
    public async Task CreateMeeting_RejectsGridLargerThan1500Cells()
    {
        var service = new MeetingService(dbContextFactory);
        var start = new DateOnly(2027, 1, 1);

        var exception = await Assert.ThrowsAsync<ArgumentException>(() =>
            service.CreateAsync(CreateRequest(start, start.AddDays(15), "Europe/Moscow", 15)));

        Assert.Contains("1500", exception.Message);
    }

    [Fact]
    public async Task Voting_AnalyzesAvailability_NoSuitableTime_AndClosesMeeting()
    {
        var service = new MeetingService(dbContextFactory);
        var date = new DateOnly(2027, 5, 1);
        var created = await service.CreateAsync(CreateRequest(date, date, "Europe/Moscow", 60));
        var participant = await service.CreateParticipantAsync(created.Meeting.ShortCode, "Участник", "Europe/Moscow");
        var cannotAttend = await service.CreateParticipantAsync(created.Meeting.ShortCode, "Не может", "Europe/Moscow");
        var cell = created.Meeting.GridCells.OrderBy(x => x.StartTime).First();

        await availabilityService.SaveAvailabilityAsync(
            created.Meeting.ShortCode,
            created.OrganizerParticipantToken,
            [new AvailabilitySelection(cell.Id, AvailabilityStatus.Available)]);
        await availabilityService.SaveAvailabilityAsync(
            created.Meeting.ShortCode,
            participant.ParticipantToken,
            [new AvailabilitySelection(cell.Id, AvailabilityStatus.IfNeeded)]);
        await availabilityService.SetNoSuitableTimeAsync(created.Meeting.ShortCode, cannotAttend.ParticipantToken, true);

        var analysis = await availabilityService.AnalyzeAvailabilityAsync(created.Meeting.ShortCode, created.OwnerToken);
        var analyzedCell = Assert.Single(analysis, x => x.Cell.Id == cell.Id);

        Assert.Equal(1, analyzedCell.AvailableCount);
        Assert.Equal(1, analyzedCell.IfNeededCount);
        Assert.Equal(1, analyzedCell.CannotCount);
        Assert.Contains("Организатор", analyzedCell.AvailableParticipants);
        Assert.Contains("Участник", analyzedCell.IfNeededParticipants);
        Assert.Contains("Не может", analyzedCell.CannotParticipants);

        await service.CloseAsync(
            created.Meeting.ShortCode,
            created.OwnerToken,
            cell.StartTime,
            cell.EndTime);

        await using var dbContext = await dbContextFactory.CreateDbContextAsync();
        var closed = await dbContext.Meetings.SingleAsync(x => x.Id == created.Meeting.Id);
        Assert.Equal(MeetingStatus.Closed, closed.Status);
        Assert.Equal(cell.StartTime, closed.SelectedStartTime);
        Assert.Equal(cell.EndTime, closed.SelectedEndTime);
    }

    [Fact]
    public async Task Retention_ArchivesKeepForeverMeeting_OnGridEndDatePlus90LocalDays()
    {
        var gridEndDate = new DateOnly(2027, 1, 1);
        var created = await new MeetingService(dbContextFactory)
            .CreateAsync(CreateRequest(gridEndDate, gridEndDate, "Europe/Berlin", 60));
        var now = new DateTimeOffset(2027, 4, 1, 12, 0, 0, TimeSpan.Zero);

        await new MeetingRetentionJob(dbContextFactory, new FixedTimeProvider(now)).ExecuteAsync();

        await using var dbContext = await dbContextFactory.CreateDbContextAsync();
        var meeting = await dbContext.Meetings
            .IgnoreQueryFilters()
            .SingleAsync(x => x.Id == created.Meeting.Id);

        Assert.Equal(MeetingStatus.Archived, meeting.Status);
        Assert.Equal(now, meeting.ArchivedAt);
    }

    [Fact]
    public async Task Retention_MarksDeleteAfterLastDayMeetingDeleted_OnGridEndDatePlusTwoLocalDays()
    {
        var gridEndDate = new DateOnly(2027, 1, 1);
        var created = await new MeetingService(dbContextFactory)
            .CreateAsync(CreateRequest(gridEndDate, gridEndDate, "Europe/Berlin", 60, RetentionMode.DeleteAfterLastDay));
        var now = new DateTimeOffset(2027, 1, 3, 0, 30, 0, TimeSpan.Zero);

        await new MeetingRetentionJob(dbContextFactory, new FixedTimeProvider(now)).ExecuteAsync();

        await using var dbContext = await dbContextFactory.CreateDbContextAsync();
        var meeting = await dbContext.Meetings
            .IgnoreQueryFilters()
            .SingleAsync(x => x.Id == created.Meeting.Id);

        Assert.Equal(MeetingStatus.Deleted, meeting.Status);
        Assert.Equal(now, meeting.DeletedAt);
        Assert.Equal(MeetingDeletionReason.RetentionExpired, meeting.DeletionReason);
    }

    [Fact]
    public async Task ManualDelete_SetsManualDeletionReason()
    {
        var date = new DateOnly(2027, 5, 1);
        var created = await new MeetingService(dbContextFactory)
            .CreateAsync(CreateRequest(date, date, "Europe/Moscow", 60));

        await new MeetingService(dbContextFactory)
            .DeleteAsync(created.Meeting.ShortCode, created.OwnerToken);

        await using var dbContext = await dbContextFactory.CreateDbContextAsync();
        var meeting = await dbContext.Meetings
            .IgnoreQueryFilters()
            .SingleAsync(x => x.Id == created.Meeting.Id);

        Assert.Equal(MeetingStatus.Deleted, meeting.Status);
        Assert.Equal(MeetingDeletionReason.Manual, meeting.DeletionReason);
    }

    [Fact]
    public async Task Retention_PhysicallyDeletesDeletedMeetingAndRelatedRowsAfter30Days()
    {
        var gridEndDate = new DateOnly(2027, 1, 1);
        var created = await new MeetingService(dbContextFactory)
            .CreateAsync(CreateRequest(gridEndDate, gridEndDate, "Europe/Moscow", 60, RetentionMode.DeleteAfterLastDay));
        var now = new DateTimeOffset(2027, 2, 10, 12, 0, 0, TimeSpan.Zero);

        await using (var dbContext = await dbContextFactory.CreateDbContextAsync())
        {
            var meeting = await dbContext.Meetings
                .IgnoreQueryFilters()
                .SingleAsync(x => x.Id == created.Meeting.Id);
            meeting.Status = MeetingStatus.Deleted;
            meeting.DeletedAt = now.AddDays(-31);
            await dbContext.SaveChangesAsync();
        }

        await new MeetingRetentionJob(dbContextFactory, new FixedTimeProvider(now)).ExecuteAsync();

        await using var verificationContext = await dbContextFactory.CreateDbContextAsync();
        Assert.False(await verificationContext.Meetings.IgnoreQueryFilters()
            .AnyAsync(x => x.Id == created.Meeting.Id));
        Assert.False(await verificationContext.GridCells.AnyAsync(x => x.MeetingId == created.Meeting.Id));
        Assert.False(await verificationContext.Participants.AnyAsync(x => x.MeetingId == created.Meeting.Id));
    }

    private static CreateMeetingRequest CreateRequest(
        DateOnly start,
        DateOnly end,
        string timeZone,
        int step,
        RetentionMode retentionMode = RetentionMode.KeepForever) => new()
        {
            Title = "Тестовая встреча",
            OrganizerName = "Организатор",
            TimeZone = timeZone,
            GridStartDate = start,
            GridEndDate = end,
            GridStepMinutes = step,
            RetentionMode = retentionMode
        };

    private sealed class TestDbContextFactory(DbContextOptions<TimeMeetDbContext> options)
        : IDbContextFactory<TimeMeetDbContext>
    {
        public TimeMeetDbContext CreateDbContext() => new(options);

        public Task<TimeMeetDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<TimeMeetDbContext>(new(options));
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}