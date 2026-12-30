using System;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;
using StellarAllegiance.Shared.Lobby;
using StellarAllegiance.Ui;
// Godot ships its own HttpClient; the lobby uses the BCL one.
using HttpClient = System.Net.Http.HttpClient;

// Gets what the Pilots screen asks for from the public lobby. Only the last question counts: an answer that comes late,
// after the next letter of a search or the next pilot, is dropped.
public sealed class PilotsLink
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private readonly PilotsView _view;
    private readonly string _lobby;
    private int _ladderAsked,
        _pilotAsked;

    public PilotsLink(PilotsView view, string lobby)
    {
        (_view, _lobby) = (view, lobby);
        view.LadderWanted += (find, sort, page) =>
            _ = Get<LadderDto>(
                $"/api/ladder?find={Uri.EscapeDataString(find)}&sort={sort}&page={page}",
                () => _ladderAsked,
                ++_ladderAsked,
                view.ShowLadder,
                missing: "This lobby has no ladder to show yet."
            );
        view.PilotWanted += name =>
            _ = Get<PilotRecordDto>(
                $"/api/pilots/{Uri.EscapeDataString(name)}",
                () => _pilotAsked,
                ++_pilotAsked,
                view.ShowPilot,
                missing: null // the list says so already
            );
    }

    private async Task Get<T>(string path, Func<int> latest, int mine, Action<T> show, string? missing)
        where T : class
    {
        T? answer = null;
        string? trouble = null;
        try
        {
            using var response = await Http.GetAsync(_lobby + path);
            if (response.StatusCode == HttpStatusCode.NotFound)
                trouble = missing;
            else
                answer = await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<T>(Json);
        }
        catch (Exception e)
        {
            Log.Warn($"[PilotsLink] {path}: {e.Message}");
            trouble = $"The lobby at {_lobby} can't be reached.";
        }
        Callable
            .From(() =>
            {
                if (latest() != mine || !GodotObject.IsInstanceValid(_view))
                    return;
                if (answer is not null)
                    show(answer);
                else if (trouble is not null)
                    _view.ShowTrouble(trouble);
            })
            .CallDeferred();
    }
}
