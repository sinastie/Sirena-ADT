#nullable enable
using System.Collections.Generic;
using System.Linq;
using Content.IntegrationTests.Fixtures;
using Content.IntegrationTests.Fixtures.Attributes;
using Content.Server.Fax;
using Content.Server.Power.Components;
using Content.Server.Power.EntitySystems;
using Content.Server.Sirena.ReservePower;
using Content.Server.Station.Systems;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.DeviceNetwork.Components;
using Content.Shared.Fax;
using Content.Shared.Fax.Components;
using Content.Shared.Paper;
using Content.Shared.Power.Components;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Network;

namespace Content.IntegrationTests.Tests.Sirena;

public sealed class SirenaReservePowerTest : GameTest
{
    public override PoolSettings PoolSettings => new() { Connected = true, DummyTicker = false, Dirty = true };

    private static readonly Vector2i[] Tiles = [new(0, 0), new(0, 1), new(1, 1), new(0, -2), new(3, 0), new(4, 0)];

    private EntityUid _station;
    private EntityUid _bridge;
    private EntityUid _centcom;
    private EntityUid _engineSmes;
    private EntityUid _spareSmes;
    private EntityUid _signer;

    [Test]
    public async Task ReservePowerFollowsCrew()
    {
        var faxes = SEntMan.System<FaxSystem>();
        var batteries = SEntMan.System<BatterySystem>();
        var papers = SEntMan.System<PaperSystem>();
        var slots = SEntMan.System<ItemSlotsSystem>();

        await BuildStation();
        await Arrive(1);

        var reserve = SComp<SirenaReservePowerComponent>(_station);
        var centcomAddress = string.Empty;
        EntityUid? offer = null;

        await Server.WaitAssertion(() =>
        {
            centcomAddress = SComp<DeviceNetworkComponent>(_centcom).Address;

            Assert.That(reserve.Stage, Is.EqualTo(SirenaReservePowerStage.Offered), "Central Command did not send the offer");
            Assert.That(reserve.Fax, Is.EqualTo(_bridge), "Offer went to the wrong fax");
            Assert.That(SComp<ApcPowerReceiverComponent>(_bridge).NeedsPower, Is.False, "Bridge fax is not on its emergency source");
            Assert.That(SComp<FaxMachineComponent>(_bridge).KnownFaxes.ContainsKey(centcomAddress), Is.True,
                "Bridge fax did not refresh its contacts after the emergency source kicked in");

            offer = PapersWith(reserve.Code).SingleOrDefault();
            Assert.That(offer, Is.Not.Null, "Offer paper was not printed on an unpowered bridge fax");
            Assert.That(slots.TryInsert(_bridge, SComp<FaxMachineComponent>(_bridge).PaperSlot, offer!.Value, null), Is.True);
        });

        await RunSeconds(3);

        await Server.WaitPost(() =>
        {
            faxes.SetDestination(_bridge, centcomAddress);
            faxes.Send(_bridge, null, new FaxSendMessage { Actor = _signer });
        });

        await RunSeconds(7);
        Assert.That(reserve.Stage, Is.EqualTo(SirenaReservePowerStage.Offered), "Unsigned paper started reserve power");

        await Server.WaitPost(() =>
        {
            Assert.That(papers.TrySign(SEntity<PaperComponent>(offer!.Value), _signer), Is.True);
            faxes.Send(_bridge, null, new FaxSendMessage { Actor = _signer });
        });

        await RunSeconds(2);

        await Server.WaitAssertion(() =>
        {
            Assert.That(reserve.Stage, Is.EqualTo(SirenaReservePowerStage.Granted), "Signed paper did not start reserve power");
            Assert.That(reserve.Fed, Is.EquivalentTo(new[] { _engineSmes }), "Reserve power went to the wrong SMES");
            Assert.That(batteries.GetCharge(_engineSmes), Is.EqualTo(SComp<BatteryComponent>(_engineSmes).MaxCharge).Within(1f));
            Assert.That(SComp<BatterySelfRechargerComponent>(_engineSmes).AutoRechargeRate,
                Is.EqualTo(SComp<PowerNetworkBatteryComponent>(_engineSmes).MaxSupply));
            Assert.That(batteries.GetCharge(_spareSmes), Is.EqualTo(0f).Within(1f), "SMES off the engine net was charged");
            Assert.That(SEntMan.HasComponent<BatterySelfRechargerComponent>(_spareSmes), Is.False);
            Assert.That(SComp<ApcPowerReceiverComponent>(_bridge).NeedsPower, Is.True, "Bridge fax was not returned to station power");
            Assert.That(SEntMan.HasComponent<SirenaEmergencyFaxComponent>(_bridge), Is.False);
        });

        var printed = 0;
        await Server.WaitPost(() =>
        {
            var returning = new NetUserId(Guid.NewGuid());
            var reservePower = SEntMan.System<SirenaReservePowerSystem>();
            reservePower.Arrive(_station, returning, EntityUid.Invalid, null);
            reservePower.Arrive(_station, returning, EntityUid.Invalid, null);
        });

        await Arrive(1);

        await Server.WaitAssertion(() =>
        {
            Assert.That(reserve.Crew, Has.Count.EqualTo(3), "Returning crew member was counted twice");
            Assert.That(reserve.Stage, Is.EqualTo(SirenaReservePowerStage.Granted), "Reserve power stopped too early");
            printed = Notices(reserve.Code);
        });

        await Arrive(2);

        await Server.WaitAssertion(() =>
        {
            Assert.That(reserve.Stage, Is.EqualTo(SirenaReservePowerStage.Closed), "Reserve power kept running for a full crew");
            Assert.That(reserve.Fed, Is.Empty);
            Assert.That(reserve.Crew, Is.Empty);
            Assert.That(SEntMan.HasComponent<BatterySelfRechargerComponent>(_engineSmes), Is.False, "Engine SMES still gets reserve power");
            Assert.That(Notices(reserve.Code), Is.EqualTo(printed + 1), "Central Command did not send the stop notice");
        });

        await Arrive(1);
        Assert.That(reserve.Crew, Is.Empty, "Closed reserve power keeps counting crew");
    }

    [Test]
    public async Task UnsignedOfferIsWithdrawnWhenCrewGathers()
    {
        await BuildStation();
        await Arrive(1);

        var reserve = SComp<SirenaReservePowerComponent>(_station);
        Assert.That(reserve.Stage, Is.EqualTo(SirenaReservePowerStage.Offered));

        await Arrive(4);

        await Server.WaitAssertion(() =>
        {
            Assert.That(reserve.Stage, Is.EqualTo(SirenaReservePowerStage.Closed));
            Assert.That(SComp<ApcPowerReceiverComponent>(_bridge).NeedsPower, Is.True, "Bridge fax stayed on its emergency source");
            Assert.That(SEntMan.HasComponent<SirenaEmergencyFaxComponent>(_bridge), Is.False);
            Assert.That(SEntMan.HasComponent<BatterySelfRechargerComponent>(_engineSmes), Is.False);
            Assert.That(Notices(reserve.Code), Is.EqualTo(2), "Central Command did not close the request on paper");
        });
    }

    [Test]
    public async Task ChiefEngineerClosesTheRequest()
    {
        var reservePower = SEntMan.System<SirenaReservePowerSystem>();

        await BuildStation();
        await Arrive(1);

        var reserve = SComp<SirenaReservePowerComponent>(_station);
        Assert.That(reserve.Stage, Is.EqualTo(SirenaReservePowerStage.Offered));

        await Server.WaitPost(() => reservePower.Arrive(_station, new NetUserId(Guid.NewGuid()), _signer, "Passenger"));
        await RunSeconds(1);
        Assert.That(reserve.Stage, Is.EqualTo(SirenaReservePowerStage.Offered), "A passenger closed the request");

        await Server.WaitPost(() => reservePower.Arrive(_station, new NetUserId(Guid.NewGuid()), _signer, "ChiefEngineer"));
        await RunSeconds(5);

        await Server.WaitAssertion(() =>
        {
            Assert.That(reserve.Stage, Is.EqualTo(SirenaReservePowerStage.Closed), "Chief engineer did not close the request");
            Assert.That(SComp<ApcPowerReceiverComponent>(_bridge).NeedsPower, Is.True, "Bridge fax stayed on its emergency source");
            Assert.That(Notices(reserve.Code), Is.EqualTo(2), "Central Command did not close the request on paper");
        });
    }

    private async Task BuildStation()
    {
        var stations = SEntMan.System<StationSystem>();
        var maps = SEntMan.System<SharedMapSystem>();
        var receivers = SEntMan.System<PowerReceiverSystem>();
        var batteries = SEntMan.System<BatterySystem>();
        var map = await Pair.CreateTestMap();

        await Server.WaitPost(() =>
        {
            _station = stations.GetStations().Single();
            stations.AddGridToStation(_station, map.Grid);
            SEntMan.RemoveComponent<SirenaReservePowerComponent>(_station);

            foreach (var tile in Tiles)
            {
                maps.SetTile(map.Grid, tile, map.Tile.Tile);
            }

            EntityCoordinates At(int x, int y) => new(map.Grid.Owner, x + 0.5f, y + 0.5f);

            _engineSmes = SSpawnAtPosition("SMESBasic", At(0, 0));
            SSpawnAtPosition("CableTerminal", At(0, 1));
            SSpawnAtPosition("CableHV", At(0, 1));
            SSpawnAtPosition("CableHV", At(1, 1));
            SSpawnAtPosition("RadiationCollector", At(1, 1));
            _spareSmes = SSpawnAtPosition("SMESBasic", At(0, -2));
            batteries.SetCharge(_engineSmes, 0f);
            batteries.SetCharge(_spareSmes, 0f);

            _bridge = SSpawnAtPosition("FaxMachineBase", At(3, 0));
            SComp<FaxMachineComponent>(_bridge).FaxName = "Мостик";
            _centcom = SSpawnAtPosition("FaxMachineCentcom", At(4, 0));
            receivers.SetNeedsPower(_centcom, false);
            _signer = SSpawnAtPosition(null, At(3, 0));
        });

        await RunSeconds(1);
    }

    private async Task Arrive(int count)
    {
        var reservePower = SEntMan.System<SirenaReservePowerSystem>();

        await Server.WaitPost(() =>
        {
            for (var i = 0; i < count; i++)
            {
                reservePower.Arrive(_station, new NetUserId(Guid.NewGuid()), EntityUid.Invalid, null);
            }
        });

        await RunSeconds(5);
    }

    private int Notices(string code)
    {
        return PapersWith(code).Count + SComp<FaxMachineComponent>(_bridge).PrintingQueue.Count(p => p.Content.Contains(code));
    }

    private List<EntityUid> PapersWith(string text)
    {
        var found = new List<EntityUid>();
        var query = SEntMan.EntityQueryEnumerator<PaperComponent>();
        while (query.MoveNext(out var uid, out var paper))
        {
            if (paper.Content.Contains(text))
                found.Add(uid);
        }

        return found;
    }
}
