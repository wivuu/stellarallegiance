using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;

namespace StellarAllegiance.Ui;

// One chat line as BBCode, for the log in flight (Chat) and in the lobby: the time, who it was said to, the name in the
// side's color, and the text in the log's own color. An order from the commander is amber.
public static class ChatFormat
{
    // The server's own lines, and answers to a slash command, carry no pilot's name.
    public static bool FromServer(ChatLine line) => string.IsNullOrEmpty(line.Name) || line.Name == "★";

    public static string ToBbcode(ChatLine line, string time, bool system = false)
    {
        string stamp = Colored(DesignTokens.TextDim, time);
        if (system || FromServer(line))
            return $"{stamp}  {Colored(DesignTokens.Text2, Escape(line.Text))}";

        bool sided = line.FromTeam < Wire.MaxTeams;
        string name = Colored(sided ? DesignTokens.FactionText(line.FromTeam) : DesignTokens.Text2, Escape(line.Name));
        if (line.Scope == ChatScope.Order)
            return $"{stamp}  {Colored(DesignTokens.Warn, "Order")}  {name}  {Colored(DesignTokens.Warn, Escape(line.Text))}";
        bool whisper = line.Scope == ChatScope.Whisper;
        string to =
            line.Scope == ChatScope.Wing ? "Wing"
            : whisper ? (line.Sent ? "Whisper to" : "Whisper")
            : line.Scope != ChatScope.Team ? "All"
            : sided ? "Team"
            : "No side";
        return $"{stamp}  {Colored(whisper ? DesignTokens.TextHi : DesignTokens.Text2, to)}  {name}  {Escape(line.Text)}";
    }

    private static string Colored(Color color, string text) => $"[color=#{color.ToHtml(false)}]{text}[/color]";

    private static string Escape(string? text) => string.IsNullOrEmpty(text) ? "" : text.Replace("[", "[lb]");
}
