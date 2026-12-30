// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;

namespace C3UI.Screens.Lobby
{
    // Divides a room's countries into teams as equal in strength as they go:
    // as many countries in each, people spread evenly, then the strengths.
    public static class C3FairTeams
    {
        public const int Usual = 1000;
        private const int Tries = 150;
        // Divisions this close to the best one are as good: asked again, the
        // host gets another of them.
        private const double Alike = 0.12;

        // A rating's strength, as the coordinator's ratings mean it (Coordinator/Strength.cs).
        public static double Power(int rating) => Math.Pow(10, (rating - Usual) / 400d);

        // How many teams the room asks for: those it is already divided into, else two.
        public static int Count(IReadOnlyList<int> teams)
        {
            int count = teams.Where(team => team != 0).Distinct().Count();
            return count >= 2 && count * 2 <= teams.Count ? count : 2;
        }

        // Each country's team, from 0. current: the teams now, in any numbers.
        public static int[] Divide(IReadOnlyList<double> powers, IReadOnlyList<bool> people, int teams, IReadOnlyList<int> current,
            Random random)
        {
            if (teams < 2 || powers.Count < teams) throw new ArgumentOutOfRangeException(nameof(teams));
            var found = new Dictionary<string, (int[] Teams, double Cost)>();
            for (int attempt = 0; attempt < Tries; attempt++)
            {
                int[] order = Enumerable.Range(0, powers.Count).OrderBy(_ => random.Next()).ToArray();
                var division = new int[powers.Count];
                for (int place = 0; place < order.Length; place++) division[order[place]] = place % teams;
                double cost = Improve(division, powers, people, teams);
                found[Name(division)] = (division, cost);
            }
            (int[] best, double least) = found.Values.OrderBy(each => each.Cost).First();
            string now = Name(current);
            if (Name(best) != now) return best;
            // Asked again: another division nearly as equal, one swap away.
            var others = new List<int[]>();
            for (int one = 0; one < best.Length; one++)
                for (int other = one + 1; other < best.Length; other++)
                {
                    if (best[one] == best[other]) continue;
                    var swapped = (int[])best.Clone();
                    (swapped[one], swapped[other]) = (swapped[other], swapped[one]);
                    if (Cost(swapped, powers, people, teams) <= least + Alike && Name(swapped) != now) others.Add(swapped);
                }
            return others.Count > 0 ? others[random.Next(others.Count)] : best;
        }

        // Swaps two countries as long as that makes the teams more equal.
        private static double Improve(int[] division, IReadOnlyList<double> powers, IReadOnlyList<bool> people, int teams)
        {
            double cost = Cost(division, powers, people, teams);
            while (true)
            {
                (int first, int second, double least) = (-1, -1, cost - 1e-9);
                for (int one = 0; one < division.Length; one++)
                    for (int other = one + 1; other < division.Length; other++)
                    {
                        if (division[one] == division[other]) continue;
                        (division[one], division[other]) = (division[other], division[one]);
                        double changed = Cost(division, powers, people, teams);
                        (division[one], division[other]) = (division[other], division[one]);
                        if (changed < least) (first, second, least) = (one, other, changed);
                    }
                if (first < 0) return cost;
                (division[first], division[second]) = (division[second], division[first]);
                cost = least;
            }
        }

        // By how much the strongest team is stronger than the weakest.
        private static double Cost(int[] division, IReadOnlyList<double> powers, IReadOnlyList<bool> people, int teams)
        {
            Span<double> sums = stackalloc double[teams];
            Span<int> persons = stackalloc int[teams];
            for (int index = 0; index < division.Length; index++)
            {
                sums[division[index]] += powers[index];
                if (people[index]) persons[division[index]]++;
            }
            (double weakest, double strongest, int fewest, int most) = (double.MaxValue, 0, int.MaxValue, 0);
            for (int team = 0; team < teams; team++)
            {
                (weakest, strongest) = (Math.Min(weakest, sums[team]), Math.Max(strongest, sums[team]));
                (fewest, most) = (Math.Min(fewest, persons[team]), Math.Max(most, persons[team]));
            }
            return strongest / weakest - 1 + 1000 * Math.Max(0, most - fewest - 1);
        }

        // The same whatever the teams are numbered.
        private static string Name(IReadOnlyList<int> division)
        {
            var numbers = new Dictionary<int, int>();
            return string.Join(",", division.Select(team =>
            {
                if (!numbers.TryGetValue(team, out int number)) numbers.Add(team, number = numbers.Count);
                return number;
            }));
        }
    }
}
