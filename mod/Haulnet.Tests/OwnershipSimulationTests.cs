using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace Haulnet.Tests;

/// <summary>
/// Host and players together in a <see cref="World"/>. One class per scenario, so that xunit runs them in parallel.
/// </summary>
public abstract class OwnershipSimulationTests
{
    protected const int Runs = 400;

    public static IEnumerable<object[]> Seeds => Enumerable.Range(0, 8).Select(batch => new object[] { batch * Runs });
}

public class SimulatedLicensedPlayersTests : OwnershipSimulationTests
{
    [Theory]
    [MemberData(nameof(Seeds))]
    public void LicensedPlayersAreAlwaysConfirmed(int firstSeed)
    {
        for (var seed = firstSeed; seed < firstSeed + Runs; seed++)
        {
            var world = new World(seed);
            var players = Enumerable.Range(0, world.Random.Next(1, 6)).Select(_ => world.Join(licensed: true)).ToList();
            if (seed % 2 == 0)
            {
                world.JunkSender = true;
            }

            world.Run(150);
            foreach (var player in players)
            {
                Assert.True(player.Outcome == "confirmed", $"seed {seed}: {player.Outcome}\n{world.Story}");
            }

            Assert.True(world.LiveTickets == 0, $"seed {seed}: a ticket stayed valid\n{world.Story}");
        }
    }
}

public class SimulatedCrashedPlayersTests : OwnershipSimulationTests
{
    [Theory]
    [MemberData(nameof(Seeds))]
    public void CrashedPlayersGetBackIn(int firstSeed)
    {
        for (var seed = firstSeed; seed < firstSeed + Runs; seed++)
        {
            var world = new World(seed);
            var first = world.Join(licensed: true);
            world.Run(world.Random.Next(1, 60));
            world.Crash(first);
            world.Run(world.Random.Next(0, 5));
            var second = world.Join(licensed: true, account: first.Account);
            world.Run(150);
            Assert.True(second.Outcome == "confirmed", $"seed {seed}: {second.Outcome}\n{world.Story}");
            Assert.NotEqual("removed", first.Outcome);
        }
    }
}

public class SimulatedCopiesOnTheHostsPcTests : OwnershipSimulationTests
{
    [Theory]
    [MemberData(nameof(Seeds))]
    public void CopiesOnTheHostsPcGetIn(int firstSeed)
    {
        for (var seed = firstSeed; seed < firstSeed + Runs; seed++)
        {
            var world = new World(seed);
            var copies = Enumerable.Range(0, 3).Select(_ => world.Join(licensed: true, account: World.HostAccount)).ToList();
            world.Run(200);
            Assert.True(copies.All(c => c.Outcome == "confirmed"),
                $"seed {seed}: {string.Join(", ", copies.Select(c => c.Outcome))}\n{world.Story}");
        }
    }
}

public class SimulatedUnlicensedPlayersTests : OwnershipSimulationTests
{
    [Theory]
    [MemberData(nameof(Seeds))]
    public void UnlicensedPlayersAreRemovedAndLicensedOnesBesideThemStay(int firstSeed)
    {
        for (var seed = firstSeed; seed < firstSeed + Runs; seed++)
        {
            var world = new World(seed);
            var licensed = world.Join(licensed: true);
            var unlicensed = world.Join(licensed: false);
            var withoutMod = world.Join(licensed: false, mod: false);
            world.Run(200);
            Assert.True(licensed.Outcome == "confirmed", $"seed {seed}: {licensed.Outcome}\n{world.Story}");
            Assert.True(unlicensed.Outcome == "removed", $"seed {seed}: {unlicensed.Outcome}\n{world.Story}");
            Assert.True(withoutMod.Outcome == "removed", $"seed {seed}: {withoutMod.Outcome}\n{world.Story}");
        }
    }
}

public class SimulatedSteamTroubleTests : OwnershipSimulationTests
{
    /// <summary>Steam down on one side or the other, or the host without a lobby or deaf to it: nobody with the mod is removed.</summary>
    [Theory]
    [MemberData(nameof(Seeds))]
    public void SteamTroubleRemovesNoLicensedPlayer(int firstSeed)
    {
        for (var seed = firstSeed; seed < firstSeed + Runs; seed++)
        {
            var world = new World(seed) { SteamAnswers = seed % 4 != 0, HostHasLobby = seed % 4 != 1, HostHearsLobby = seed % 4 != 3 };
            if (seed % 4 == 2)
            {
                world.HostHangsAt = world.Random.Next(0, 30);
            }

            var player = world.Join(licensed: true);
            world.Run(300);
            Assert.True(player.Outcome is "confirmed" or "unchecked", $"seed {seed}: {player.Outcome}\n{world.Story}");
        }
    }
}
