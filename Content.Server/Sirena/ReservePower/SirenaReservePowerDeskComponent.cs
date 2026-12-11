using Content.Shared.Roles;
using Robust.Shared.Prototypes;

namespace Content.Server.Sirena.ReservePower;

[RegisterComponent]
public sealed partial class SirenaReservePowerDeskComponent : Component
{
    [DataField]
    public List<string> BridgeFaxNames = new();

    [DataField]
    public List<ProtoId<JobPrototype>> StopJobs = new();
}
