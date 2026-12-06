using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Data;

namespace Antiphon.Server.Composition;

internal static class ExpectationWatchdogFactory
{
    public static ExpectationWatchdogService Create(
        AppDbContext db, IExpectationWatchdogStore store, IUnitOfWork work, ISetBasedWriter writer,
        ExpectationLedger ledger, TimeProvider time, DelegationSettings? delegation = null,
        IExpectationCatchUp? catchUp = null, SupervisionSettings? supervision = null,
        ExpectationTimingSettings? timing = null, SessionDeliveryProfile? deliveryProfile = null,
        RetentionSettings? retention = null)
    {
        var reader = new ExpectationSnapshotReader(new ExpectationSnapshotStore(db), delegation, supervision, timing, retention);
        return new ExpectationWatchdogService(store, work, writer, reader.ReadAsync, ledger, time, catchUp, timing,
            deliveryProfile is null ? null : async (destination, ct) =>
                (await deliveryProfile.ForSessionAsync(new SessionDeliveryProfileStore(db), destination, ct)).SingleWriteMaxBytes);
    }
}
