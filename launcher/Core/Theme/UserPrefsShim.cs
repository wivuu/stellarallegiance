// The game's DesignTokens.cs asks the player's settings for the teams' colors. The launcher shows no teams, so this
// stands in for client/scripts/UserPrefs.cs and always answers with the default pair.
public static class UserPrefs
{
    public enum TeamColorPair
    {
        BlueRed,
        BlueOrange,
        TealPink,
    }

    public static TeamColorPair TeamColors => TeamColorPair.BlueRed;
}
