using TimeMeet.Domain.Entities;
using TimeMeet.Domain.Enums;

namespace TimeMeet.Web.Components.Shared;

/// <summary>
/// Генератор демо-данных для отладочной страницы /heatmap-demo.
/// Не использовать в production-коде.
/// </summary>
public static class DemoMeetingFactory
{
    public static Meeting Create(
        DateOnly startDate,
        DateOnly endDate,
        int startHour,
        int endHour,
        int stepMinutes)
    {
        if (endDate < startDate)
            throw new ArgumentException("Дата окончания не может быть раньше даты начала.", nameof(endDate));
        if (endDate > startDate.AddMonths(1))
            throw new ArgumentException("Интервал дат не может превышать один месяц.", nameof(endDate));
        if (startHour is < 0 or > 23)
            throw new ArgumentOutOfRangeException(nameof(startHour));
        if (endHour <= startHour || endHour > 24)
            throw new ArgumentOutOfRangeException(nameof(endHour));
        if (stepMinutes is not (15 or 30 or 60))
            throw new ArgumentOutOfRangeException(nameof(stepMinutes));

        var meeting = new Meeting
        {
            Id = Guid.NewGuid(),
            ShortCode = "DEMO0001",
            OwnerToken = "demo-owner",
            Title = "Demo",
            OrganizerName = "Организатор",
            TimeZone = "UTC",
            GridStartDate = startDate,
            GridEndDate = endDate,
            GridStepMinutes = stepMinutes,
            CreatedAt = DateTimeOffset.UtcNow,
            Status = MeetingStatus.Active
        };

        for (var date = startDate; date <= endDate; date = date.AddDays(1))
        {
            for (var h = startHour; h < endHour; h++)
            {
                for (var minute = 0; minute < 60; minute += stepMinutes)
                {
                    var t = date.ToDateTime(new TimeOnly(h, minute), DateTimeKind.Utc);
                    meeting.GridCells.Add(new GridCell
                    {
                        Id = Guid.NewGuid(),
                        MeetingId = meeting.Id,
                        StartTime = new DateTimeOffset(t),
                        EndTime = new DateTimeOffset(t.AddMinutes(stepMinutes))
                    });
                }
            }
        }

        return meeting;
    }
}