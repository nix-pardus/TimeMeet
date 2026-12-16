using System.Text;
using TimeMeet.Domain.Entities;
using TimeMeet.Infrastructure.Export;

namespace TimeMeet.UnitTests;

public sealed class CalendarExporterTests
{
    [Fact]
    public async Task ExportAsync_SerializesMeetingAsIcalendarEvent()
    {
        var meeting = new Meeting
        {
            Id = Guid.NewGuid(),
            ShortCode = "abc123",
            OwnerToken = "owner-token",
            Title = "Planning, review;",
            Description = "First line\nSecond line",
            OrganizerName = "Meeting host",
            TimeZone = "Europe/Moscow",
            SelectedStartTime = new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.FromHours(3)),
            SelectedEndTime = new DateTimeOffset(2026, 12, 17, 13, 0, 0, TimeSpan.FromHours(3))
        };

        var content = Encoding.UTF8.GetString(await new CalendarExporter().ExportAsync(meeting));

        Assert.Contains("BEGIN:VCALENDAR", content);
        Assert.Contains("PRODID:-//TimeMeet//RU", content);
        Assert.Contains("DTSTART:20261217T090000Z", content);
        Assert.Contains("DTEND:20261217T100000Z", content);
        Assert.Contains("SUMMARY:Planning\\, review\\;", content);
        Assert.Contains("DESCRIPTION:First line\\nSecond line", content);
        Assert.Contains("ORGANIZER", content);
        Assert.Contains("mailto:noreply@timemeet.local", content);
        Assert.Contains("CN=Meeting host", content);
    }

    [Fact]
    public async Task ExportAsync_RejectsMeetingWithoutSelectedTime()
    {
        var meeting = new Meeting
        {
            Id = Guid.NewGuid(),
            ShortCode = "abc123",
            OwnerToken = "owner-token",
            Title = "Planning",
            OrganizerName = "Meeting host",
            TimeZone = "Europe/Moscow"
        };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => new CalendarExporter().ExportAsync(meeting));
    }
}
