using Funbit.Ets.Telemetry.Server.Data;

namespace PairingTests
{
    static partial class Program
    {
        const string LoginUsersVdf = @"// written by Steam
""users""
{
	""76561198000000001""
	{
		""AccountName""		""first""
		""PersonaName""		""Big \""Rig\"" \\ Joe""
		""MostRecent""		""0""
	}
	// second account
	""76561198000000002""
	{
		""AccountName""		""second""
		""PersonaName""		""Night Hauler""
		""MostRecent""		""1""
	}
	""76561200960265728""
	{
		""PersonaName""		""High Id""
		""MostRecent""		""0""
	}
}
";

        static void SteamPersonaPick()
        {
            Check(SteamPersona.PickPersonaName(LoginUsersVdf, 39734273) == "Big \"Rig\" \\ Joe",
                "the signed-in user is picked by SteamID64, escapes and comments read");
            Check(SteamPersona.PickPersonaName(LoginUsersVdf, 39734274) == "Night Hauler", "another signed-in user");
            Check(SteamPersona.PickPersonaName(LoginUsersVdf, unchecked((int)3000000000u)) == "High Id",
                "an account id above int.MaxValue maps to its SteamID64");
            Check(SteamPersona.PickPersonaName(LoginUsersVdf, 0) == "Night Hauler",
                "no signed-in user: the only MostRecent account");
            Check(SteamPersona.PickPersonaName(LoginUsersVdf, 12345) == null, "a signed-in user missing from the file is null");
            Check(SteamPersona.PickPersonaName(LoginUsersVdf.Replace("\"0\"", "\"1\""), 0) == null,
                "no signed-in user and several MostRecent accounts is null");
            Check(SteamPersona.PickPersonaName(LoginUsersVdf.Replace("\"1\"", "\"0\""), 0) == null,
                "no signed-in user and no MostRecent account is null");
            Check(SteamPersona.PickPersonaName(@"""users"" { ""76561198000000001"" { ""PersonaName"" """" } }", 39734273) == null,
                "an empty persona name is null");
            Check(SteamPersona.PickPersonaName("", 0) == null, "an empty file is null");
            Check(SteamPersona.PickPersonaName("\"users\" { \"76561198000000001\" { \"PersonaName\" \"Cut", 39734273) == "Cut",
                "a truncated file still reads what it holds");
            Check(SteamPersona.PickPersonaName("\"users\" \"flat\"", 0) == null, "a users value that is not a block is null");
        }
    }
}
