namespace Content.Server.Sirena.ReservePower;

[RegisterComponent]
public sealed partial class SirenaReservePowerDeskComponent : Component
{
    [DataField]
    public List<string> BridgeFaxNames = new();
}
