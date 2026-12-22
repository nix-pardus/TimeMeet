using Microsoft.AspNetCore.Identity;
using TimeMeet.Application.Meetings;
using TimeMeet.Domain.Entities;

namespace TimeMeet.Infrastructure.Meetings;

public sealed class PasswordService : IPasswordService
{
    private static readonly PasswordHasher<Meeting> MeetingPasswordHasher = new();
    private static readonly PasswordHasher<Participant> ParticipantPasswordHasher = new();

    public string HashMeetingPassword(Meeting meeting, string password) =>
        MeetingPasswordHasher.HashPassword(meeting, password);

    public bool VerifyMeetingPassword(Meeting meeting, string passwordHash, string password) =>
        MeetingPasswordHasher.VerifyHashedPassword(meeting, passwordHash, password) != PasswordVerificationResult.Failed;

    public string HashParticipantPassword(Participant participant, string password) =>
        ParticipantPasswordHasher.HashPassword(participant, password);

    public bool VerifyParticipantPassword(Participant participant, string passwordHash, string password) =>
        ParticipantPasswordHasher.VerifyHashedPassword(participant, passwordHash, password) != PasswordVerificationResult.Failed;
}
