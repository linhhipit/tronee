using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Fact]
    public void Signing_session_restore_requires_the_48_hour_deadline_to_fit_in_both_UTC_and_local_time()
    {
        var id = Guid.NewGuid();
        var original = new SigningDocument(Guid.NewGuid(), "fixture/original");
        SigningSession Restore(DateTimeOffset openedAt) =>
            SigningSession.Restore(id, original, openedAt, SigningStage.AwaitingSignatures, null, [], null);

        var utcLimit = DateTimeOffset.MaxValue.ToOffset(TimeSpan.FromHours(-7));
        var localLimit = new DateTimeOffset(DateTime.MaxValue, TimeSpan.FromHours(7));
        foreach (var deadline in new[] { DateTimeOffset.MaxValue, utcLimit, localLimit })
        {
            var lastOpening = deadline.AddHours(-48);
            var tooLate = lastOpening.AddTicks(1);

            var restored = Restore(lastOpening);
            Assert.Equal(deadline, restored.Deadline);
            Assert.Equal(deadline.Offset, restored.Deadline.Offset);
            Assert.Throws<ContractHistoryMismatchException>(() => Restore(tooLate));
        }
    }
}
