using System.Linq;
using Content.Server.Chat.Systems;
using Content.Server.Fax;
using Content.Server.GameTicking;
using Content.Server.Shuttles.Components;
using Content.Shared.Administration.Logs;
using Content.Shared.Database;
using Content.Shared.Dataset;
using Content.Shared.DeviceNetwork;
using Content.Shared.DeviceNetwork.Events;
using Content.Shared.Fax.Components;
using Content.Shared.GameTicking;
using Content.Shared.Paper;
using Content.Shared.Roles;
using Content.Shared.Sirena.CCVar;
using Robust.Shared.Audio;
using Robust.Shared.Configuration;
using Robust.Shared.Network;
using Robust.Shared.Prototypes;
using Robust.Shared.Random;

namespace Content.Server.Sirena.ReservePower;

public sealed partial class SirenaReservePowerSystem : EntitySystem
{
    [Dependency] private IConfigurationManager _cfg = default!;
    [Dependency] private IPrototypeManager _proto = default!;
    [Dependency] private IRobustRandom _random = default!;
    [Dependency] private ISharedAdminLogManager _adminLog = default!;
    [Dependency] private ChatSystem _chat = default!;
    [Dependency] private FaxSystem _fax = default!;
    [Dependency] private GameTicker _ticker = default!;
    [Dependency] private SirenaBridgeFaxSystem _bridgeFax = default!;
    [Dependency] private SirenaMainSmesSystem _mainSmes = default!;

    private const string CentcomStampName = "stamp-component-stamped-name-centcom";
    private const string CentcomStampState = "paper_stamp-centcom";
    private static readonly Color CentcomStampColor = Color.FromHex("#006600");
    private static readonly ProtoId<LocalizedDatasetPrototype> Operators = "CentComOperatorNames";
    private static readonly ProtoId<SoundCollectionPrototype> PowerOnSound = "ADTPowerOn";
    private static readonly ProtoId<SoundCollectionPrototype> PowerOffSound = "ADTPowerOff";

    public override void Initialize()
    {
        base.Initialize();

        SubscribeLocalEvent<PlayerSpawnCompleteEvent>(OnPlayerSpawn);
        SubscribeLocalEvent<RoundStartedEvent>(OnRoundStarted);
        SubscribeLocalEvent<SirenaReservePowerDeskComponent, DeviceNetworkPacketEvent>(OnDeskPacket);
    }

    private void OnPlayerSpawn(PlayerSpawnCompleteEvent ev)
    {
        if (!ev.Silent)
            Arrive(ev.Station, ev.Player.UserId, ev.Mob, ev.JobId);
    }

    private void OnRoundStarted(RoundStartedEvent ev)
    {
        var query = EntityQueryEnumerator<SirenaReservePowerComponent>();
        while (query.MoveNext(out var station, out var reserve))
        {
            CheckCrew((station, reserve));
        }
    }

    public void Arrive(EntityUid station, NetUserId user, EntityUid mob, string? job)
    {
        if (!HasComp<StationCentcommComponent>(station))
            return;

        var reserve = EnsureComp<SirenaReservePowerComponent>(station);
        if (reserve.Stage == SirenaReservePowerStage.Closed)
            return;

        if (job != null && FindDesk() is { } desk && desk.StopJobs.Contains(job))
        {
            Close((station, reserve), Loc.GetString("sirena-reserve-power-chief",
                ("job", _proto.Index<JobPrototype>(job).LocalizedName),
                ("name", Name(mob))));
            return;
        }

        if (!reserve.Crew.Add(user))
            return;

        if (_ticker.RunLevel == GameRunLevel.InRound)
            CheckCrew((station, reserve));
    }

    private void CheckCrew(Entity<SirenaReservePowerComponent> station)
    {
        var crew = station.Comp.Crew.Count;

        if (crew >= _cfg.GetCVar(SirenaCVars.ReservePowerStopCrew))
        {
            Close(station);
            return;
        }

        if (station.Comp.Stage != SirenaReservePowerStage.Waiting || !_cfg.GetCVar(SirenaCVars.ReservePowerEnabled))
            return;

        if (crew > _cfg.GetCVar(SirenaCVars.ReservePowerMaxCrew))
            Close(station);
        else if (crew >= _cfg.GetCVar(SirenaCVars.ReservePowerMinCrew))
            Offer(station);
    }

    private void Offer(Entity<SirenaReservePowerComponent> station)
    {
        if (FindDesk() is not { } desk)
            return;

        if (_bridgeFax.Find(station, desk.BridgeFaxNames) is not { } fax)
            return;

        station.Comp.Stage = SirenaReservePowerStage.Offered;
        station.Comp.Fax = fax;
        station.Comp.Code = Loc.GetString("sirena-reserve-power-code", ("number", _random.Next(1000, 10000).ToString()));

        _bridgeFax.SwitchToEmergency(fax);

        Print(fax, "sirena-reserve-power-offer-name", Loc.GetString("sirena-reserve-power-offer",
            ("station", Name(station)),
            ("code", station.Comp.Code),
            ("stop", _cfg.GetCVar(SirenaCVars.ReservePowerStopCrew)),
            ("operator", PickOperator())));

        _adminLog.Add(LogType.Action, LogImpact.Medium,
            $"Central Command offered reserve power to {ToPrettyString(station):station} via {ToPrettyString(fax):fax}, request {station.Comp.Code}");
    }

    private void OnDeskPacket(Entity<SirenaReservePowerDeskComponent> desk, ref DeviceNetworkPacketEvent args)
    {
        if (!args.Data.TryGetValue(DeviceNetworkConstants.Command, out string? command) || command != FaxConstants.FaxPrintCommand)
            return;

        if (!args.Data.TryGetValue(FaxConstants.FaxPaperContentData, out string? content))
            return;

        var query = EntityQueryEnumerator<SirenaReservePowerComponent>();
        while (query.MoveNext(out var station, out var reserve))
        {
            if (reserve.Stage != SirenaReservePowerStage.Offered || !content.Contains(reserve.Code))
                continue;

            args.Data.TryGetValue(FaxConstants.FaxPaperStampedByData, out List<StampDisplayInfo>? stamps);
            if (IsSignedOriginal(stamps))
                Grant((station, reserve), args.Sender);
            else
                Print(args.Sender, "sirena-reserve-power-unsigned-name",
                    Loc.GetString("sirena-reserve-power-unsigned", ("code", reserve.Code)));

            return;
        }
    }

    private static bool IsSignedOriginal(List<StampDisplayInfo>? stamps)
    {
        if (stamps == null)
            return false;

        return stamps.Any(s => s.Type == StampType.Signature)
            && stamps.Any(s => s.Type == StampType.RubberStamp && s.StampedName == CentcomStampName);
    }

    private void Grant(Entity<SirenaReservePowerComponent> station, EntityUid replyFax)
    {
        var smes = _mainSmes.Find(station);
        if (smes.Count == 0)
        {
            Print(replyFax, "sirena-reserve-power-no-smes-name",
                Loc.GetString("sirena-reserve-power-no-smes", ("code", station.Comp.Code)));
            return;
        }

        station.Comp.Stage = SirenaReservePowerStage.Granted;
        foreach (var uid in smes)
        {
            if (_mainSmes.Feed(uid))
                station.Comp.Fed.Add(uid);
        }

        _chat.DispatchStationAnnouncement(station,
            Loc.GetString("sirena-reserve-power-announcement", ("stop", _cfg.GetCVar(SirenaCVars.ReservePowerStopCrew))),
            Loc.GetString("sirena-reserve-power-sender"),
            announcementSound: new SoundCollectionSpecifier(PowerOnSound));

        _bridgeFax.SwitchToStation(station.Comp.Fax);

        _adminLog.Add(LogType.Action, LogImpact.Medium,
            $"Central Command started reserve power for {ToPrettyString(station):station} on {station.Comp.Fed.Count} SMES, request {station.Comp.Code}");
    }

    private void Close(Entity<SirenaReservePowerComponent> station, string? chief = null)
    {
        var stage = station.Comp.Stage;
        var crew = station.Comp.Crew.Count;

        station.Comp.Stage = SirenaReservePowerStage.Closed;
        station.Comp.Crew.Clear();

        if (stage == SirenaReservePowerStage.Granted)
            Revoke(station, crew, chief);
        else if (stage == SirenaReservePowerStage.Offered)
            Withdraw(station, crew, chief);
    }

    private void Revoke(Entity<SirenaReservePowerComponent> station, int crew, string? chief)
    {
        var stopped = 0;
        foreach (var uid in station.Comp.Fed)
        {
            if (_mainSmes.Unfeed(uid))
                stopped++;
        }

        station.Comp.Fed.Clear();

        var notice = chief == null ? "sirena-reserve-power-stop" : "sirena-reserve-power-stop-chief";
        if (BridgeFax(station) is { } fax)
        {
            Print(fax, "sirena-reserve-power-stop-name", Loc.GetString(notice,
                ("station", Name(station)),
                ("code", station.Comp.Code),
                ("crew", crew),
                ("chief", chief ?? string.Empty),
                ("operator", PickOperator())));
        }

        var announcement = chief == null
            ? "sirena-reserve-power-stop-announcement"
            : "sirena-reserve-power-stop-chief-announcement";
        _chat.DispatchStationAnnouncement(station,
            Loc.GetString(announcement, ("crew", crew), ("chief", chief ?? string.Empty)),
            Loc.GetString("sirena-reserve-power-sender"),
            announcementSound: new SoundCollectionSpecifier(PowerOffSound));

        _adminLog.Add(LogType.Action, LogImpact.Medium,
            $"Central Command stopped reserve power for {ToPrettyString(station):station} on {stopped} SMES, request {station.Comp.Code}");
    }

    private void Withdraw(Entity<SirenaReservePowerComponent> station, int crew, string? chief)
    {
        var notice = chief == null ? "sirena-reserve-power-withdrawn" : "sirena-reserve-power-withdrawn-chief";
        if (BridgeFax(station) is { } fax)
        {
            Print(fax, "sirena-reserve-power-withdrawn-name", Loc.GetString(notice,
                ("code", station.Comp.Code),
                ("crew", crew),
                ("chief", chief ?? string.Empty),
                ("operator", PickOperator())));
        }

        _bridgeFax.SwitchToStation(station.Comp.Fax);

        _adminLog.Add(LogType.Action, LogImpact.Low,
            $"Central Command withdrew the reserve power offer for {ToPrettyString(station):station}, request {station.Comp.Code}");
    }

    private SirenaReservePowerDeskComponent? FindDesk()
    {
        var desks = EntityQueryEnumerator<SirenaReservePowerDeskComponent>();
        return desks.MoveNext(out var desk) ? desk : null;
    }

    private EntityUid? BridgeFax(Entity<SirenaReservePowerComponent> station)
    {
        if (station.Comp.Fax is { } fax && !TerminatingOrDeleted(fax))
            return fax;

        return null;
    }

    private void Print(EntityUid fax, string nameLoc, string content)
    {
        var printout = new FaxPrintout(content, Loc.GetString(nameLoc), null, null, CentcomStampState,
            [new StampDisplayInfo { StampedName = CentcomStampName, StampedColor = CentcomStampColor }]);

        _fax.Receive(fax, printout, Loc.GetString("sirena-reserve-power-sender"));
    }

    private string PickOperator()
    {
        return Loc.GetString(_random.Pick(_proto.Index(Operators).Values));
    }
}
