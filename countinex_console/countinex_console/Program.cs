// See https://aka.ms/new-console-template for more information
// File: Program.cs
// .NET 7+ console app. Compile & run with `dotnet run` in a new console project.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace BlackjackSimulator
{
    #region Models & Config
    public enum Action { Hit, Stand, Double, Split, Surrender }
    public enum Outcome { Win, Lose, Push, Blackjack, Surrender }
    public record Rules
    {
        public int Decks { get; init; } = 6;
        public bool DealerHitsSoft17 { get; init; } = true; // H17
        public bool DoubleAfterSplit { get; init; } = true; // DAS
        public bool LateSurrender { get; init; } = true;
        public bool InsuranceOffered { get; init; } = true;
        public double BlackjackPayout { get; init; } = 1.5; // 3:2 = 1.5
        public int MaxSplits { get; init; } = 3; // total hands by splitting
        public bool ResplitAces { get; init; } = false;
        public double Penetration { get; init; } = 0.75; // fraction before shuffle (e.g., 0.75 used)
    }

    public record SimConfig
    {
        public Rules Rules { get; init; } = new();
        public long HandsToSimulate { get; init; } = 1000;
        public int Seed { get; init; } = Environment.TickCount;
        public double StartingBankroll { get; init; } = 1000.0;
        // Bet spread: list of (minTrueCount => betSize), sorted ascending by minTrueCount
        public SortedDictionary<int, double> BetSpread { get; init; } = new(new DescendingIntComparer())
        {
            // default simple spread: TC <=0 -> 1, TC1->2, TC2->4, TC3->8, TC4->16
            {-99, 1}, {1, 2}, {2, 4}, {3, 8}, {4, 16}
        };
        // Optional Monte Carlo runs to estimate risk of ruin
        public int MonteCarloSessions { get; init; } = 0; // 0 = disabled
        public string OutputCsvPath { get; init; } = "blackjack_sim.csv";
    }

    // comparer for SortedDictionary to iterate descending by key (trueCounts)
    public class DescendingIntComparer : IComparer<int>
    {
        public int Compare(int x, int y) => y.CompareTo(x);
    }

    public struct Card
    {
        public int Rank; // 1-13 (1=Ace, 11=J, 12=Q, 13=K)
        public Card(int rank) => Rank = rank;
        public int BlackjackValue => Rank >= 10 ? 10 : (Rank == 1 ? 11 : Rank);
        public override string ToString() => Rank switch
        {
            1 => "A",
            11 => "J",
            12 => "Q",
            13 => "K",
            _ => Rank.ToString()
        };
    }

    public class Shoe
    {
        private readonly List<Card> _cards = new();
        private readonly Random _rng;
        private readonly int _decks;
        private int _cutIndex;
        public int CardsDealtSinceShuffle { get; private set; } = 0;

        public Shoe(int decks, int seed)
        {
            _decks = decks;
            _rng = new Random(seed);
            ResetAndShuffle();
        }

        public void ResetAndShuffle()
        {
            _cards.Clear();
            for (int d = 0; d < _decks; d++)
                for (int r = 1; r <= 13; r++)
                    for (int s = 0; s < 4; s++)
                        _cards.Add(new Card(r));
            // Shuffle (Fisher-Yates)
            for (int i = _cards.Count - 1; i >= 1; i--)
            {
                int j = _rng.Next(i + 1);
                var tmp = _cards[j];
                _cards[j] = _cards[i];
                _cards[i] = tmp;
            }
            CardsDealtSinceShuffle = 0;
            // will set cut index when needed externally by penetration settings
            _cutIndex = 0;
        }

        public int CardsRemaining => _cards.Count - CardsDealtSinceShuffle;
        public double DecksRemaining => Math.Max(0.0, CardsRemaining / 52.0);

        // Draw one card from top (index = dealt count)
        public Card Draw()
        {
            if (CardsDealtSinceShuffle >= _cards.Count)
                throw new InvalidOperationException("Shoe exhausted - shuffle should have occurred.");
            var c = _cards[CardsDealtSinceShuffle++];
            return c;
        }
    }

    public class Hand
    {
        public List<Card> Cards { get; } = new();
        public bool IsSplitAceHand { get; set; } = false;
        public void Add(Card c) => Cards.Add(c);

        public (int BestTotal, bool IsSoft) BestValue()
        {
            int total = 0;
            int aceCount = 0;
            foreach (var c in Cards)
            {
                if (c.Rank == 1) { aceCount++; total += 11; }
                else total += c.Rank >= 10 ? 10 : c.Rank;
            }
            while (total > 21 && aceCount > 0)
            {
                total -= 10;
                aceCount--;
            }
            return (total, aceCount > 0);
        }

        public bool IsBlackjack => Cards.Count == 2 && BestValue().BestTotal == 21;
        public bool IsBusted => BestValue().BestTotal > 21;
        public bool IsPair => Cards.Count == 2 && Cards[0].Rank == Cards[1].Rank;
        public override string ToString() => string.Join(" ", Cards.Select(c => c.ToString()));
    }

    public class CountSystem
    {
        public int RunningCount { get; private set; } = 0;
        public void AddCard(Card c)
        {
            int v = HiLoValue(c);
            RunningCount += v;
        }
        public static int HiLoValue(Card c)
        {
            int rank = c.Rank;
            if (rank >= 2 && rank <= 6) return 1;
            if (rank >= 7 && rank <= 9) return 0;
            return -1; // 10, J, Q, K, A
        }
        public int TrueCount(double decksRemaining)
        {
            if (decksRemaining <= 0.0) return RunningCount;
            double tc = RunningCount / decksRemaining;
            return (int)Math.Round(tc, MidpointRounding.AwayFromZero);
        }
        public void Reset() => RunningCount = 0;
    }

    // Deviation entry
    public record Deviation
    {
        public string Key { get; init; } = ""; // e.g., "16v10" meaning 16 vs dealer 10
        public int ThresholdTC { get; init; } = 0; // use deviation when TC >= ThresholdTC
        public Action DeviatedAction { get; init; } = Action.Stand;
    }

    #endregion

    #region Strategy Engine
    public static class StrategyEngine
    {
        // Basic strategy rules simplified but robust for common rule sets.
        // Returns the basic strategy action for a single hand vs dealer upcard.
        // NOTE: This function implements a canonical single-deck-like basic strategy approximation
        // that works well for general multi-deck rules; it's intentionally algorithmic to keep code compact.
        public static Action BasicStrategy(Hand playerHand, Card dealerUp, Rules rules, bool canDouble, bool canSplit, bool canSurrender)
        {
            var (total, isSoft) = playerHand.BestValue();
            int up = dealerUp.Rank >= 10 ? 10 : (dealerUp.Rank == 1 ? 11 : dealerUp.Rank);

            // Pairs
            if (playerHand.IsPair && canSplit)
            {
                int r = playerHand.Cards[0].Rank;
                // Common pair splitting rules
                if (r == 1) return Action.Split;
                if (r == 8) return Action.Split;
                if (r == 9)
                {
                    if (up != 7 && up != 10 && up != 11) return Action.Split;
                }
                if (r == 7)
                {
                    if (up <= 7) return Action.Split;
                }
                if (r == 6)
                {
                    if (up <= 6) return Action.Split;
                }
                if (r == 5) { /* treat as 10 */ }
                if (r == 4)
                {
                    if (up == 5 || up == 6) return Action.Split;
                }
                if (r == 3 || r == 2)
                {
                    if (up <= 7) return Action.Split;
                }
            }

            // Soft totals
            if (isSoft)
            {
                // Soft 20 and 19
                if (total >= 19) return Action.Stand;
                if (total == 18)
                {
                    if (up <= 8 && canDouble && up >= 3 && up <= 6) return Action.Double;
                    if (up <= 8 && up >= 2) return Action.Stand;
                }
                if (total <= 17)
                {
                    if (canDouble && up >= 3 && up <= 6) return Action.Double;
                    if (total <= 17) return Action.Hit;
                }
            }

            // Hard totals
            if (!isSoft)
            {
                if (total >= 17) return Action.Stand;
                if (total >= 13 && total <= 16)
                {
                    if (up <= 6) return Action.Stand;
                    else return Action.Hit;
                }
                if (total == 12)
                {
                    if (up >= 4 && up <= 6) return Action.Stand;
                    else return Action.Hit;
                }
                if (total <= 11)
                {
                    if (total == 11 && canDouble) return Action.Double;
                    if (total == 10 && canDouble && up <= 9) return Action.Double;
                    if (total == 9 && canDouble && up >= 3 && up <= 6) return Action.Double;
                    return Action.Hit;
                }
            }

            return Action.Hit;
        }

        // Deviation application: if a deviation matches situation and TC >= threshold, override.
        public static Action ApplyDeviations(Action basicAction, Hand playerHand, Card dealerUp, int trueCount, List<Deviation> deviations)
        {
            string key = BuildKey(playerHand, dealerUp);
            // exact match deviations (we keep deviations keyed by e.g. "16v10" etc.)
            var match = deviations.FirstOrDefault(d => d.Key.Equals(key, StringComparison.OrdinalIgnoreCase) && trueCount >= d.ThresholdTC);
            if (match != null) return match.DeviatedAction;
            return basicAction;
        }

        public static string BuildKey(Hand h, Card dealerUp)
        {
            var (total, isSoft) = h.BestValue();
            int up = dealerUp.Rank >= 10 ? 10 : (dealerUp.Rank == 1 ? 11 : dealerUp.Rank);
            // For pairs, key format "pair{rank}v{up}" else "Hv{up}" or "Sv{up}" for soft
            if (h.IsPair) return $"{h.Cards[0].Rank}pv{up}";
            if (isSoft) return $"S{total}v{up}";
            return $"H{total}v{up}";
        }

        // Load default Illustrious 18 + Fab 4 deviations (commonly used TC thresholds).
        public static List<Deviation> DefaultDeviations()
        {
            // This is a curated subset with common thresholds; tweak as needed.
            var list = new List<Deviation>
            {
                // Format: key, threshold, action (example: 16 vs 10, stand at TC >= 0 (deviation: stand instead of hit))
                new() { Key = "H16v10", ThresholdTC = 0, DeviatedAction = Action.Stand }, // 16 vs 10 stand at TC>=0
                new() { Key = "H15v10", ThresholdTC = 4, DeviatedAction = Action.Stand }, // 15 vs 10 stand at TC>=4
                new() { Key = "H13v2", ThresholdTC = -1, DeviatedAction = Action.Stand }, // 13 vs 2 stand at TC>=-1
                new() { Key = "H12v3", ThresholdTC = 2, DeviatedAction = Action.Stand },
                new() { Key = "H12v2", ThresholdTC = 3, DeviatedAction = Action.Stand },
                new() { Key = "H12v4", ThresholdTC = 0, DeviatedAction = Action.Stand },
                new() { Key = "H12v5", ThresholdTC = 0, DeviatedAction = Action.Stand },
                new() { Key = "H12v6", ThresholdTC = 0, DeviatedAction = Action.Stand },
                new() { Key = "H11vA", ThresholdTC = 1, DeviatedAction = Action.Double }, // treat up Ace as 11
                new() { Key = "H10v10", ThresholdTC = 4, DeviatedAction = Action.Double },
                new() { Key = "H10vA", ThresholdTC = 4, DeviatedAction = Action.Double },
                // Fab 4 / Insurance-related deviations not included here; insurance normally avoided.
                // Pair/Split deviations:
                new() { Key = "8p v5".Replace(" ",""), ThresholdTC = 0, DeviatedAction = Action.Split } // placeholder example
            };

            // Normalize a couple keys (since dealer Ace is stored as 11 in our key builder)
            // Note: to add more deviations, the user can add keys matching StrategyEngine.BuildKey format.
            return list;
        }
    }
    #endregion

    #region Simulator
    public class Simulator
    {
        private readonly SimConfig _cfg;
        private readonly Shoe _shoe;
        private readonly CountSystem _count;
        private readonly Random _rng;
        private readonly List<Deviation> _deviations;
        private readonly StreamWriter _csvWriter;
        private long _handIndex = 0;
        private double _bankroll;

        public Simulator(SimConfig cfg, List<Deviation> deviations = null)
        {
            _cfg = cfg;
            _shoe = new Shoe(cfg.Rules.Decks, cfg.Seed);
            _count = new CountSystem();
            _rng = new Random(cfg.Seed + 1);
            _deviations = deviations ?? StrategyEngine.DefaultDeviations();
            _csvWriter = new StreamWriter(cfg.OutputCsvPath, false, Encoding.UTF8) { AutoFlush = true };
            _bankroll = cfg.StartingBankroll;
            WriteCsvHeader();
        }

        private void WriteCsvHeader()
        {
            _csvWriter.WriteLine("SessionId,HandIndex,Bet,PlayerCards,DealerUp,DealerHole,RunningCount,TrueCount,ActionSeq,Outcome,Payout,Bankroll");
        }

        // Determine bet from BetSpread using true count
        private double DetermineBet(int trueCount)
        {
            foreach (var kv in _cfg.BetSpread)
            {
                if (trueCount >= kv.Key) return kv.Value;
            }
            // fallback to smallest
            return _cfg.BetSpread.Values.Last();
        }

        private void ShuffleIfNeeded()
        {
            var remainFraction = _shoe.DecksRemaining / _cfg.Rules.Decks;
            // Using penetration: shuffle when dealt fraction >= penetration -> when remaining < (1-penetration)
            double remBeforeShuffle = 1.0 - _cfg.Rules.Penetration;
            if (remainFraction <= remBeforeShuffle || _shoe.CardsRemaining < 52)
            {
                _shoe.ResetAndShuffle();
                _count.Reset();
            }
        }

        // Play one session of HandsToSimulate
        public (double totalProfit, long handsSimmed) RunSession(Guid sessionId)
        {
            long hands = 0;
            double profit = 0.0;

            while (hands < _cfg.HandsToSimulate)
            {
                ShuffleIfNeeded();

                _handIndex++;
                hands++;

                // Compute true count from shoe
                int tc = _count.TrueCount(_shoe.DecksRemaining);

                double bet = DetermineBet(tc);
                if (bet > _bankroll) bet = Math.Max(1.0, _bankroll); // can't bet more than bankroll; bet min 1 if bankroll >0

                // Deal initial cards
                var playerHand = new Hand();
                var playerHand2 = new Hand(); // used for splits inside resolution flow (we'll handle simple split 1 level for clarity)
                var dealerUp = _shoe.Draw(); _count.AddCard(dealerUp);
                var dealerHole = _shoe.Draw(); _count.AddCard(dealerHole);
                var p1 = _shoe.Draw(); _count.AddCard(p1);
                var p2 = _shoe.Draw(); _count.AddCard(p2);
                playerHand.Add(p1); playerHand.Add(p2);

                // Early blackjack checks
                bool dealerBJ = (dealerUp.Rank == 1 || dealerUp.Rank >= 10) && (new Hand { Cards = { dealerUp, dealerHole } }.IsBlackjack);
                bool playerBJ = playerHand.IsBlackjack;

                double payout = 0.0;
                string actionSeq = "";

                if (playerBJ && dealerBJ)
                {
                    // push
                    payout = 0.0;
                    LogRow(sessionId, _handIndex, bet, playerHand, dealerUp, dealerHole, _count.RunningCount, tc, "BJ/BJ", Outcome.Push, payout);
                    // bankroll unchanged
                    continue;
                }
                else if (playerBJ)
                {
                    payout = bet * _cfg.Rules.BlackjackPayout;
                    _bankroll += payout;
                    profit += payout;
                    LogRow(sessionId, _handIndex, bet, playerHand, dealerUp, dealerHole, _count.RunningCount, tc, "PlayerBJ", Outcome.Blackjack, payout);
                    continue;
                }
                else if (dealerBJ)
                {
                    payout = -bet;
                    _bankroll += payout;
                    profit += payout;
                    LogRow(sessionId, _handIndex, bet, playerHand, dealerUp, dealerHole, _count.RunningCount, tc, "DealerBJ", Outcome.Lose, payout);
                    continue;
                }

                // Play player hand (no insurance / surrender decision simplified)
                var playerHands = new List<(Hand hand, double bet, bool doubled, bool surrendered)>();
                playerHands.Add((playerHand, bet, false, false));

                // Simple split handling (one level of split; can be extended)
                for (int i = 0; i < playerHands.Count; i++)
                {
                    var entry = playerHands[i];
                    var hand = entry.hand;
                    bool canSplit = hand.IsPair && playerHands.Count <= _cfg.Rules.MaxSplits;
                    bool canDouble = true;
                    bool canSurrender = _cfg.Rules.LateSurrender;

                    Action basic = StrategyEngine.BasicStrategy(hand, dealerUp, _cfg.Rules, canDouble, canSplit, canSurrender);
                    int currentTC = _count.TrueCount(_shoe.DecksRemaining);
                    Action withDeviation = StrategyEngine.ApplyDeviations(basic, hand, dealerUp, currentTC, _deviations);

                    Action chosen = withDeviation;

                    // Implement chosen action
                    if (chosen == Action.Split && canSplit)
                    {
                        // perform split: create two hands
                        var a = new Hand(); a.Add(hand.Cards[0]);
                        var b = new Hand(); b.Add(hand.Cards[1]);
                        // draw one card to each
                        var ca = _shoe.Draw(); _count.AddCard(ca); a.Add(ca);
                        var cb = _shoe.Draw(); _count.AddCard(cb); b.Add(cb);
                        playerHands[i] = (a, entry.bet, false, false);
                        playerHands.Insert(i + 1, (b, entry.bet, false, false));
                        continue; // process newly created hand later
                    }

                    // Double
                    if (chosen == Action.Double && canDouble)
                    {
                        // draw one card and stop
                        var card = _shoe.Draw(); _count.AddCard(card); hand.Add(card);
                        entry = (hand, entry.bet * 2, true, false);
                        playerHands[i] = entry;
                        continue;
                    }

                    // Surrender
                    if (chosen == Action.Surrender && canSurrender)
                    {
                        entry = (hand, entry.bet, false, true);
                        playerHands[i] = entry;
                        continue;
                    }

                    // Hit until stand or bust
                    if (chosen == Action.Hit)
                    {
                        while (true)
                        {
                            var card = _shoe.Draw(); _count.AddCard(card); hand.Add(card);
                            var (t, _) = hand.BestValue();
                            actionSeq += $"H({card}) ";
                            if (t >= 21) break;
                            // re-evaluate basic strategy for hits (no deviations applied mid-hit for simplicity)
                            var nextAction = StrategyEngine.BasicStrategy(hand, dealerUp, _cfg.Rules, canDouble: false, canSplit: false, canSurrender: false);
                            if (nextAction == Action.Stand) break;
                        }
                        playerHands[i] = (hand, entry.bet, entry.doubled, false);
                    }
                }

                // Dealer plays
                var dealerHand = new Hand();
                dealerHand.Add(dealerUp); dealerHand.Add(dealerHole);
                while (true)
                {
                    var (dTotal, dSoft) = dealerHand.BestValue();
                    bool hit = false;
                    if (dTotal < 17) hit = true;
                    else if (dTotal == 17 && dSoft && _cfg.Rules.DealerHitsSoft17) hit = true;
                    if (!hit) break;
                    var c = _shoe.Draw(); _count.AddCard(c); dealerHand.Add(c);
                }

                // Resolve each player hand
                foreach (var ph in playerHands)
                {
                    var hand = ph.hand;
                    double thisBet = ph.bet;
                    bool surrendered = ph.surrendered;
                    double thisPayout = 0.0;
                    Outcome o;
                    if (surrendered)
                    {
                        thisPayout = -0.5 * thisBet;
                        o = Outcome.Surrender;
                    }
                    else
                    {
                        if (hand.IsBusted())
                        {
                            thisPayout = -thisBet;
                            o = Outcome.Lose;
                        }
                        else
                        {
                            var (pt, _) = hand.BestValue();
                            var (dt, _) = dealerHand.BestValue();
                            if (dealerHand.IsBusted())
                            {
                                thisPayout = thisBet;
                                o = Outcome.Win;
                            }
                            else
                            {
                                if (pt > dt)
                                {
                                    thisPayout = thisBet;
                                    o = Outcome.Win;
                                }
                                else if (pt < dt)
                                {
                                    thisPayout = -thisBet;
                                    o = Outcome.Lose;
                                }
                                else
                                {
                                    thisPayout = 0.0; o = Outcome.Push;
                                }
                            }
                        }
                    }
                    _bankroll += thisPayout;
                    profit += thisPayout;
                    LogRow(sessionId, _handIndex, thisBet, hand, dealerUp, dealerHole, _count.RunningCount, tc, actionSeq.Trim(), o, thisPayout);
                }
            }

            return (profit, hands);
        }

        private void LogRow(Guid sessionId, long handIndex, double bet, Hand playerHand, Card dealerUp, Card dealerHole,
            int runningCount, int trueCount, string actionSeq, Outcome outcome, double payout)
        {
            string line = string.Join(",",
                sessionId.ToString(),
                handIndex.ToString(),
                bet.ToString(CultureInfo.InvariantCulture),
                Quote(playerHand.ToString()),
                dealerUp.ToString(),
                dealerHole.ToString(),
                runningCount.ToString(),
                trueCount.ToString(),
                Quote(actionSeq),
                outcome.ToString(),
                payout.ToString(CultureInfo.InvariantCulture),
                _bankroll.ToString(CultureInfo.InvariantCulture)
            );
            _csvWriter.WriteLine(line);
        }

        private static string Quote(string s) => $"\"{s.Replace("\"", "\"\"")}\"";

        public void Dispose() => _csvWriter?.Dispose();
    }

    static class HandExtensions
    {
        public static bool IsBusted(this Hand h) => h.BestValue().BestTotal > 21;
    }
    #endregion

    #region Program Entry
    class Program
    {
        static void Main(string[] args)
        {
            // Minimal console inputs; for more robust UI replace with argument parsing or a config file.
            var rules = new Rules
            {
                Decks = 6,
                DealerHitsSoft17 = true,
                DoubleAfterSplit = true,
                LateSurrender = true,
                InsuranceOffered = false,
                BlackjackPayout = 1.5,
                MaxSplits = 3,
                ResplitAces = false,
                Penetration = 0.75
            };

            var cfg = new SimConfig
            {
                Rules = rules,
                HandsToSimulate = 1000,
                MonteCarloSessions = 0,
                Seed = 12345,
                StartingBankroll = 1000.0,
                OutputCsvPath = "blackjack_sim.csv",
                BetSpread = new SortedDictionary<int, double>(new DescendingIntComparer())
                {
                    {-99, 1}, {1, 2}, {2, 4}, {3, 8}, {4, 16}
                }
            };

            Console.WriteLine("Blackjack simulator (C#) - starting...");
            Console.WriteLine($"Config: Hands={cfg.HandsToSimulate}, Decks={cfg.Rules.Decks}, H17={cfg.Rules.DealerHitsSoft17}, DAS={cfg.Rules.DoubleAfterSplit}");
            Console.WriteLine($"CSV output: {cfg.OutputCsvPath}");

            var deviations = StrategyEngine.DefaultDeviations();

            var sim = new Simulator(cfg, deviations);
            var sessionId = Guid.NewGuid();
            var (profit, hands) = sim.RunSession(sessionId);
            Console.WriteLine($"Session complete. Hands: {hands}, Profit: {profit:F2}");
            Console.WriteLine($"Per-hand CSV written to {cfg.OutputCsvPath}");
            sim.Dispose();

            // Basic summarization (CSV contains per-hand detail for deeper analysis)
            Console.WriteLine("Done.");
        }
    }
    #endregion
}
