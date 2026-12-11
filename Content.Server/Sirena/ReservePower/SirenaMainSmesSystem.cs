using System.Linq;
using Content.Server.Ame.Components;
using Content.Server.NodeContainer.EntitySystems;
using Content.Server.Power.Components;
using Content.Server.Power.EntitySystems;
using Content.Server.Power.Generation.Teg;
using Content.Server.Power.SMES;
using Content.Server.Singularity.Components;
using Content.Server.Solar.Components;
using Content.Server.Station.Systems;
using Content.Server.Tesla.Components;
using Content.Shared.ADT.Power.Generation.FissionGenerator;
using Content.Shared.NodeContainer;
using Content.Shared.Power.Components;

namespace Content.Server.Sirena.ReservePower;

public sealed partial class SirenaMainSmesSystem : EntitySystem
{
    [Dependency] private BatterySystem _battery = default!;
    [Dependency] private NodeContainerSystem _nodes = default!;
    [Dependency] private StationSystem _station = default!;

    private static readonly Type[] EngineGenerators =
    [
        typeof(RadiationCollectorComponent),
        typeof(TeslaCoilComponent),
        typeof(GasTurbineComponent),
        typeof(AmeControllerComponent),
        typeof(TegGeneratorComponent),
    ];

    public List<EntityUid> Find(EntityUid station)
    {
        var engine = new List<EntityUid>();
        var generator = new List<EntityUid>();

        var query = EntityQueryEnumerator<SmesComponent, BatteryChargerComponent, NodeContainerComponent>();
        while (query.MoveNext(out var uid, out _, out var charger, out var container))
        {
            if (_station.GetOwningStation(uid) != station || HasComp<BatterySelfRechargerComponent>(uid))
                continue;

            if (!_nodes.TryGetNode<Node>(container, charger.NodeId, out var input) || input.NodeGroup is not { } net)
                continue;

            if (net.Nodes.Any(node => IsEngine(node.Owner)))
                engine.Add(uid);
            else if (net.Nodes.Any(node => IsGenerator(node.Owner)))
                generator.Add(uid);
        }

        return engine.Count > 0 ? engine : generator;
    }

    public bool Feed(EntityUid smes)
    {
        if (!TryComp<BatteryComponent>(smes, out var battery) || !TryComp<PowerNetworkBatteryComponent>(smes, out var network))
            return false;

        _battery.SetCharge((smes, battery), battery.MaxCharge);
        AddComp(smes, new BatterySelfRechargerComponent { AutoRechargeRate = network.MaxSupply });
        return true;
    }

    public bool Unfeed(EntityUid smes)
    {
        return RemComp<BatterySelfRechargerComponent>(smes);
    }

    private bool IsEngine(EntityUid uid)
    {
        return EngineGenerators.Any(type => HasComp(uid, type));
    }

    private bool IsGenerator(EntityUid uid)
    {
        return HasComp<PowerSupplierComponent>(uid) && !HasComp<SolarPanelComponent>(uid);
    }
}
