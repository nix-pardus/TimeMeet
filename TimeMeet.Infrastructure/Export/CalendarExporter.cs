using System.Text;
using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using Ical.Net.Serialization;
using TimeMeet.Application.Meetings;
using TimeMeet.Domain.Entities;

namespace TimeMeet.Infrastructure.Export;

public sealed class CalendarExporter : ICalendarExporter
{
    public Task<byte[]> ExportAsync(Meeting meeting, CancellationToken cancellationToken = default)
    {
        if (meeting.SelectedStartTime is null || meeting.SelectedEndTime is null)
            throw new InvalidOperationException("У встречи нет выбранного времени.");

        var calendar = new Calendar
        {
            ProductId = "-//TimeMeet//RU",
            Version = "2.0"
        };
        calendar.Events.Add(new CalendarEvent
        {
            Uid = $"{meeting.Id}@timemeet",
            DtStamp = CalDateTime.UtcNow,
            Start = new CalDateTime(meeting.SelectedStartTime.Value.UtcDateTime),
            End = new CalDateTime(meeting.SelectedEndTime.Value.UtcDateTime),
            Summary = meeting.Title,
            Description = meeting.Description ?? string.Empty,
            Organizer = new Organizer
            {
                CommonName = meeting.OrganizerName,
                Value = new Uri("mailto:noreply@timemeet.local")
            }
        });

        var content = new CalendarSerializer(calendar).SerializeToString()
            ?? throw new InvalidOperationException("Не удалось сформировать файл календаря.");
        return Task.FromResult(Encoding.UTF8.GetBytes(content));
    }
}
