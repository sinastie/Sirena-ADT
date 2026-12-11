namespace Content.Server.Sirena.ReservePower;

[RegisterComponent, Access(typeof(SirenaBridgeFaxSystem))]
public sealed partial class SirenaEmergencyFaxComponent : Component
{
    [DataField]
    public bool NeededPower = true;
}
