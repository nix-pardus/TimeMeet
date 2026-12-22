using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Npgsql;
using TimeMeet.Application.Meetings;
using TimeMeet.Domain.Entities;
using TimeMeet.Domain.Enums;
using TimeMeet.Infrastructure.Data;

namespace TimeMeet.Infrastructure.Meetings;

public sealed class MeetingService : IMeetingService
{
    private const string Base62 = "0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ";
    private const int MaxParticipantCellCount = 50_000;
    private readonly IDbContextFactory<TimeMeetDbContext> dbContextFactory;
    private readonly IParticipantIdentifier participantIdentifier;
    private readonly IPasswordService passwordService;
    private readonly IMemoryCache? memoryCache;

    public MeetingService(
        IDbContextFactory<TimeMeetDbContext> dbContextFactory,
        IParticipantIdentifier participantIdentifier,
        IPasswordService passwordService,
        IMemoryCache? memoryCache)
    {
        this.dbContextFactory = dbContextFactory;
        this.participantIdentifier = participantIdentifier;
        this.passwordService = passwordService;
        this.memoryCache = memoryCache;
    }

    public MeetingService(IDbContextFactory<TimeMeetDbContext> dbContextFactory)
        : this(dbContextFactory, new ParticipantIdentifier(), new PasswordService(), null)
    {
    }

    public async Task<CreatedMeeting> CreateAsync(CreateMeetingRequest request, CancellationToken cancellationToken = default)
    {
        await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        Validate(request);
        var timeZone = TimeZoneInfo.FindSystemTimeZoneById(request.TimeZone);
        var now = DateTimeOffset.UtcNow;
        var meeting = new Meeting
        {
            Id = Guid.NewGuid(),
            ShortCode = await CreateUniqueShortCodeAsync(dbContext, cancellationToken),
            OwnerToken = participantIdentifier.CreateToken(),
            Title = request.Title.Trim(),
            Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim(),
            OrganizerName = request.OrganizerName.Trim(),
            TimeZone = request.TimeZone,
            Status = MeetingStatus.Active,
            RetentionMode = request.RetentionMode,
            AllowAnonymous = true,
            AllowRegistration = false,
            GridStartDate = request.GridStartDate,
            GridEndDate = request.GridEndDate,
            GridStepMinutes = request.GridStepMinutes,
            CreatedAt = now
        };

        if (!string.IsNullOrWhiteSpace(request.OrganizerPassword))
            meeting.OwnerPasswordHash = passwordService.HashMeetingPassword(meeting, request.OrganizerPassword);

        var organizerParticipant = new Participant
        {
            Id = Guid.NewGuid(),
            MeetingId = meeting.Id,
            DisplayName = request.OrganizerName.Trim(),
            TimeZone = request.TimeZone,
            ParticipantToken = participantIdentifier.CreateToken(),
            ParticipantPasswordHash = null,
            IsOrganizer = true,
            CreatedAt = now,
            UpdatedAt = now
        };
        meeting.Participants.Add(organizerParticipant);

        for (var date = request.GridStartDate; date <= request.GridEndDate; date = date.AddDays(1))
        {
            var localDayStart = DateTime.SpecifyKind(date.ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified);
            var localDayEnd = DateTime.SpecifyKind(date.AddDays(1).ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified);
            var utcStart = TimeZoneInfo.ConvertTimeToUtc(localDayStart, timeZone);
            var utcEnd = TimeZoneInfo.ConvertTimeToUtc(localDayEnd, timeZone);

            for (var utcTime = utcStart; utcTime < utcEnd; utcTime = utcTime.AddMinutes(request.GridStepMinutes))
            {
                var utcNext = utcTime.AddMinutes(request.GridStepMinutes);
                var localStart = TimeZoneInfo.ConvertTimeFromUtc(utcTime, timeZone);
                var localEnd = TimeZoneInfo.ConvertTimeFromUtc(utcNext, timeZone);
                if (localStart.Date != date.ToDateTime(TimeOnly.MinValue).Date || utcNext > utcEnd) continue;

                meeting.GridCells.Add(new GridCell
                {
                    Id = Guid.NewGuid(),
                    MeetingId = meeting.Id,
                    StartTime = new DateTimeOffset(utcTime),
                    EndTime = new DateTimeOffset(utcNext)
                });
            }
        }

        dbContext.Meetings.Add(meeting);
        await dbContext.SaveChangesAsync(cancellationToken);
        return new CreatedMeeting(meeting, meeting.OwnerToken, organizerParticipant.ParticipantToken);
    }

    public async Task<Meeting?> GetForOwnerAsync(string shortCode, string ownerToken, CancellationToken cancellationToken = default)
    {
        await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);

        return await dbContext.Meetings
            .IgnoreQueryFilters()
            .Include(x => x.GridCells)
            .ThenInclude(x => x.Availabilities)
            .Include(x => x.Participants)
            .ThenInclude(x => x.Availabilities)
            .SingleOrDefaultAsync(x => x.ShortCode == shortCode && x.OwnerToken == ownerToken, cancellationToken);
    }

    public async Task<Meeting?> GetByShortCodeAsync(string shortCode, CancellationToken cancellationToken = default)
    {
        await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);

        return await dbContext.Meetings
            .IgnoreQueryFilters()
            .SingleOrDefaultAsync(x => x.ShortCode == shortCode, cancellationToken);
    }

    public async Task<ParticipantMeeting?> GetForParticipantAsync(string shortCode, string? participantToken, CancellationToken cancellationToken = default)
    {
        await using var dbContext = await dbContextFactory
            .CreateDbContextAsync(cancellationToken);

        var meeting = await dbContext.Meetings
            .IgnoreQueryFilters()
            .Include(x => x.GridCells
            .OrderBy(x => x.StartTime))
            .Include(x => x.Participants)
            .ThenInclude(x => x.Availabilities)
            .SingleOrDefaultAsync(x => x.ShortCode == shortCode, cancellationToken);

        if (meeting is null)
            return null;

        var participant = string.IsNullOrWhiteSpace(participantToken)
            ? null
            : meeting.Participants.SingleOrDefault(x => x.ParticipantToken == participantToken);

        return new ParticipantMeeting(meeting, participant);
    }

    public async Task<CreatedParticipant> CreateParticipantAsync(string shortCode, string displayName, string timeZone, string? password = null, CancellationToken cancellationToken = default)
    {
        await using var dbContext = await dbContextFactory
            .CreateDbContextAsync(cancellationToken);

        var meeting = await dbContext.Meetings
            .SingleOrDefaultAsync(x => x.ShortCode == shortCode, cancellationToken)
            ?? throw new ArgumentException("Встреча не найдена.", nameof(shortCode));

        ValidateVotingIsOpen(meeting);

        if (string.IsNullOrWhiteSpace(displayName) || displayName.Trim().Length > 50)
            throw new ArgumentException("Укажите имя длиной до 50 символов.", nameof(displayName));

        ValidateOptionalPassword(password);

        ValidateTimeZone(timeZone);

        if (await dbContext.Participants.CountAsync(x => x.MeetingId == meeting.Id, cancellationToken) >= 100)
            throw new InvalidOperationException("Достигнут лимит участников встречи.");

        var cellCount = await dbContext.GridCells.CountAsync(x => x.MeetingId == meeting.Id, cancellationToken);
        var participantCount = await dbContext.Participants.CountAsync(x => x.MeetingId == meeting.Id, cancellationToken);
        if ((long)(participantCount + 1) * cellCount > MaxParticipantCellCount)
            throw new InvalidOperationException("Превышен лимит объёма голосования для этой встречи.");

        var normalizedDisplayName = displayName.Trim();
        var normalizedDisplayNameForComparison = normalizedDisplayName.ToUpperInvariant();
        if (await dbContext.Participants.AnyAsync(
                x => x.MeetingId == meeting.Id && x.DisplayName.ToUpper() == normalizedDisplayNameForComparison,
                cancellationToken))
        {
            throw new InvalidOperationException("Это имя уже используется. Добавьте фамилию или инициал.");
        }

        var now = DateTimeOffset.UtcNow;

        var participant = new Participant
        {
            Id = Guid.NewGuid(),
            MeetingId = meeting.Id,
            DisplayName = normalizedDisplayName,
            TimeZone = timeZone,
            ParticipantToken = participantIdentifier.CreateToken(),
            CreatedAt = now,
            UpdatedAt = now
        };

        if (!string.IsNullOrWhiteSpace(password))
            participant.ParticipantPasswordHash = passwordService.HashParticipantPassword(participant, password);

        dbContext.Participants.Add(participant);
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_Participants_MeetingId_DisplayName" })
        {
            throw new InvalidOperationException("Это имя уже используется. Добавьте фамилию или инициал.", exception);
        }
        return new CreatedParticipant(participant, participant.ParticipantToken);
    }

    public async Task<AuthenticatedParticipant> AuthenticateParticipantAsync(string shortCode, string displayName, string password, CancellationToken cancellationToken = default)
    {
        await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var meeting = await dbContext.Meetings
            .SingleOrDefaultAsync(x => x.ShortCode == shortCode, cancellationToken)
            ?? throw new ArgumentException("Встреча не найдена.", nameof(shortCode));

        ValidateVotingIsOpen(meeting);

        if (string.IsNullOrWhiteSpace(displayName) || string.IsNullOrWhiteSpace(password))
            throw new UnauthorizedAccessException("Укажите имя и пароль участника.");

        var participant = await dbContext.Participants
            .SingleOrDefaultAsync(x => x.MeetingId == meeting.Id && x.DisplayName == displayName.Trim(), cancellationToken)
            ?? throw new UnauthorizedAccessException("Неверное имя или пароль.");

        var passwordIsValid = participant.IsOrganizer
            ? meeting.OwnerPasswordHash is not null &&
              passwordService.VerifyMeetingPassword(meeting, meeting.OwnerPasswordHash, password)
            : participant.ParticipantPasswordHash is not null &&
              passwordService.VerifyParticipantPassword(participant, participant.ParticipantPasswordHash, password);

        if (!passwordIsValid)
        {
            throw new UnauthorizedAccessException("Неверное имя или пароль.");
        }

        return new AuthenticatedParticipant(participant, participant.ParticipantToken);
    }

    public async Task<AuthenticatedOwner> AuthenticateOwnerAsync(string shortCode, string password, CancellationToken cancellationToken = default)
    {
        await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var meeting = await dbContext.Meetings
            .IgnoreQueryFilters()
            .SingleOrDefaultAsync(x => x.ShortCode == shortCode, cancellationToken)
            ?? throw new ArgumentException("Встреча не найдена.", nameof(shortCode));

        if (string.IsNullOrWhiteSpace(password) || meeting.OwnerPasswordHash is null ||
            !passwordService.VerifyMeetingPassword(meeting, meeting.OwnerPasswordHash, password))
        {
            throw new UnauthorizedAccessException("Неверный пароль организатора.");
        }

        return new AuthenticatedOwner(meeting, meeting.OwnerToken);
    }

    public async Task ArchiveAsync(string shortCode, string ownerToken, CancellationToken cancellationToken = default)
    {
        await SetRetentionStatusAsync(shortCode, ownerToken, MeetingStatus.Archived, cancellationToken);
    }

    public async Task DeleteAsync(string shortCode, string ownerToken, CancellationToken cancellationToken = default)
    {
        await SetRetentionStatusAsync(shortCode, ownerToken, MeetingStatus.Deleted, cancellationToken);
    }

    private async Task SetRetentionStatusAsync(string shortCode, string ownerToken, MeetingStatus status, CancellationToken cancellationToken)
    {
        await using var dbContext = await dbContextFactory
            .CreateDbContextAsync(cancellationToken);

        var meeting = await dbContext.Meetings
            .SingleOrDefaultAsync(x => x.ShortCode == shortCode && x.OwnerToken == ownerToken, cancellationToken)
            ?? throw new UnauthorizedAccessException("Доступ к встрече запрещён.");

        if (meeting.Status is MeetingStatus.Archived or MeetingStatus.Deleted)
        {
            throw new InvalidOperationException("Встреча уже скрыта.");
        }

        var now = DateTimeOffset.UtcNow;
        meeting.Status = status;
        if (status == MeetingStatus.Archived)
        {
            meeting.ArchivedAt = now;
        }
        else
        {
            meeting.DeletedAt = now;
            meeting.DeletionReason = MeetingDeletionReason.Manual;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        MeetingAnalysisCache.Invalidate(memoryCache, shortCode);
    }

    public async Task CloseAsync(string shortCode, string ownerToken, DateTimeOffset? selectedStartTime, DateTimeOffset? selectedEndTime, CancellationToken cancellationToken = default)
    {
        await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var meeting = await dbContext.Meetings
            .SingleOrDefaultAsync(x => x.ShortCode == shortCode && x.OwnerToken == ownerToken, cancellationToken)
            ?? throw new UnauthorizedAccessException("Доступ к встрече запрещён.");

        if (meeting.Status != MeetingStatus.Active)
            throw new InvalidOperationException("Встреча уже закрыта.");

        if ((selectedStartTime is null) != (selectedEndTime is null) ||
            (selectedStartTime is not null && selectedEndTime is not null && selectedStartTime.Value >= selectedEndTime.Value))
        {
            throw new ArgumentException("Итоговое окно указано некорректно.");
        }

        meeting.SelectedStartTime = selectedStartTime?.ToUniversalTime();
        meeting.SelectedEndTime = selectedEndTime?.ToUniversalTime();
        meeting.Status = MeetingStatus.Closed;
        meeting.ClosedAt = DateTimeOffset.UtcNow;

        await dbContext.SaveChangesAsync(cancellationToken);
        MeetingAnalysisCache.Invalidate(memoryCache, shortCode);
    }

    private static void Validate(CreateMeetingRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Title) || request.Title.Trim().Length > 100)
            throw new ArgumentException("Название встречи обязательно и не должно превышать 100 символов.", nameof(request));

        if (request.Description?.Length > 1000) 
            throw new ArgumentException("Описание не должно превышать 1000 символов.", nameof(request));

        ValidateOptionalPassword(request.OrganizerPassword);

        if (string.IsNullOrWhiteSpace(request.OrganizerName) || request.OrganizerName.Trim().Length > 50) 
            throw new ArgumentException("Укажите имя организатора длиной до 50 символов.", nameof(request));

        ValidateTimeZone(request.TimeZone);

        var organizerTimeZone = TimeZoneInfo.FindSystemTimeZoneById(request.TimeZone);
        var organizerToday = DateOnly.FromDateTime(
            TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, organizerTimeZone));

        if (request.GridStepMinutes is not (15 or 30 or 60))
            throw new ArgumentException("Шаг сетки должен быть 15, 30 или 60 минут.", nameof(request));

        if (request.GridEndDate < request.GridStartDate)
            throw new ArgumentException("Диапазон дат сетки указан некорректно.", nameof(request));

        if (request.GridStartDate < organizerToday)
            throw new ArgumentException("Дата начала не может быть в прошлом.", nameof(request));

        var dayCount = request.GridEndDate.DayNumber - request.GridStartDate.DayNumber + 1;

        var maximumCellCount = dayCount * (24 * 60 / request.GridStepMinutes);

        if (maximumCellCount > 1500) 
            throw new ArgumentException("Сетка не должна содержать более 1500 ячеек.", nameof(request));
    }

    private static void ValidateVotingIsOpen(Meeting meeting)
    {
        if (meeting.Status != MeetingStatus.Active)
            throw new InvalidOperationException("Голосование закрыто.");
    }

    private static void ValidateOptionalPassword(string? password)
    {
        if (!string.IsNullOrEmpty(password) && password.Length < 4)
            throw new ArgumentException("Пароль должен содержать минимум 4 символа.", nameof(password));
    }

    private static void ValidateTimeZone(string timeZone) 
    {
        if (string.IsNullOrWhiteSpace(timeZone) || !TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out _))
            throw new ArgumentException("Укажите корректный часовой пояс.", nameof(timeZone)); 
    }

    private static async Task<string> CreateUniqueShortCodeAsync(TimeMeetDbContext dbContext, CancellationToken ct) 
    {
        for (var i = 0; i < 10; i++) 
        {
            var code = CreateBase62Token(8);
            if (!await dbContext.Meetings.AnyAsync(x => x.ShortCode == code, ct))
                return code;
        }

        throw new InvalidOperationException("Не удалось сгенерировать код встречи.");
    }

    private static string CreateBase62Token(int length)
    {
        Span<byte> bytes = stackalloc byte[length]; 
        RandomNumberGenerator.Fill(bytes); 
        return string.Create(
            length, 
            bytes.ToArray(), 
            static (result, source) => 
            {
                for (var i = 0; i < result.Length; i++)
                    result[i] = Base62[source[i] % Base62.Length];
            }); 
    }
}
