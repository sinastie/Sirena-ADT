using Content.Server.Fax;
using Content.Server.Power.Components;
using Content.Server.Power.EntitySystems;
using Content.Server.Station.Systems;
using Content.Shared.Examine;
using Content.Shared.Fax.Components;
using Content.Shared.Power;

namespace Content.Server.Sirena.ReservePower;

public sealed partial class SirenaBridgeFaxSystem : EntitySystem
{
    [Dependency] private FaxSystem _fax = default!;
    [Dependency] private PowerReceiverSystem _receiver = default!;
    [Dependency] private StationSystem _station = default!;

    public override void Initialize()
    {
        base.Initialize();

        SubscribeLocalEvent<SirenaEmergencyFaxComponent, PowerChangedEvent>(OnPowerChanged);
        SubscribeLocalEvent<SirenaEmergencyFaxComponent, ExaminedEvent>(OnExamined);
    }

    public EntityUid? Find(EntityUid station, List<string> bridgeNames)
    {
        EntityUid? command = null;

        var query = EntityQueryEnumerator<FaxMachineComponent>();
        while (query.MoveNext(out var uid, out var fax))
        {
            if (_station.GetOwningStation(uid) != station)
                continue;

            if (bridgeNames.Exists(name => fax.FaxName.Contains(name, StringComparison.OrdinalIgnoreCase)))
                return uid;

            if (fax.ReceiveStationGoal)
                command ??= uid;
        }

        return command;
    }

    public void SwitchToEmergency(EntityUid fax)
    {
        if (!TryComp<ApcPowerReceiverComponent>(fax, out var receiver))
        {
            _fax.Refresh(fax);
            return;
        }

        EnsureComp<SirenaEmergencyFaxComponent>(fax).NeededPower = receiver.NeedsPower;
        _receiver.SetNeedsPower(fax, false, receiver);

        if (receiver.Powered)
            _fax.Refresh(fax);
    }

    public void SwitchToStation(EntityUid? fax)
    {
        if (fax is not { } uid || !TryComp<SirenaEmergencyFaxComponent>(uid, out var emergency))
            return;

        _receiver.SetNeedsPower(uid, emergency.NeededPower);
        RemComp(uid, emergency);
    }

    private void OnPowerChanged(Entity<SirenaEmergencyFaxComponent> ent, ref PowerChangedEvent args)
    {
        if (args.Powered)
            _fax.Refresh(ent);
    }

    private void OnExamined(Entity<SirenaEmergencyFaxComponent> ent, ref ExaminedEvent args)
    {
        if (args.IsInDetailsRange)
            args.PushMarkup(Loc.GetString("sirena-reserve-power-fax-examine"));
    }
}
