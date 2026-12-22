using System.Security.Cryptography;
using TimeMeet.Application.Meetings;

namespace TimeMeet.Infrastructure.Meetings;

public sealed class ParticipantIdentifier : IParticipantIdentifier
{
    public string CreateToken()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }
}
