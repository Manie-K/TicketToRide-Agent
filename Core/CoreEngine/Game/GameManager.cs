using CoreEngine.Cards;
using CoreEngine.GameActions;
using CoreEngine.Helpers;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace CoreEngine.Game
{
    public enum GameMode { Live, Record, Replay }

    public class GameManager
    {
        // ── Singleton ─────────────────────────────────────────────────────────────
        public static GameManager Instance { get; private set; } = null!;

        // ── Shared RNG (inject a seeded Random for deterministic replay) ──────────
        public Random Rng { get; }

        // ── Decks ────────────────────────────────────────────────────────────────
        public CardDeck<TicketCard> LongTicketsDeck { get; private set; } = null!;
        public CardDeck<TicketCard> TicketsDeck { get; private set; } = null!;
        public CardDeck<TrainCard> TrainsDeck { get; private set; } = null!;
        public CardDeck<TrainCard> UsedCardsDeck { get; private set; } = null!;

        // ── Face-up train card market (5 slots; null = empty slot) ───────────────
        public List<TrainCard?> FaceUpCards { get; private set; } = new(5) { null, null, null, null, null };

        // ── Board ────────────────────────────────────────────────────────────────
        public List<City> Cities { get; private set; } = new();
        public List<Route> Routes { get; private set; } = new();

        // ── Players ──────────────────────────────────────────────────────────────
        public List<Player> Players { get; private set; }
        public Player CurrentPlayer { get; private set; }

        // ── Mode / recorder ───────────────────────────────────────────────────────
        public GameMode GameMode { get; init; }
        private readonly Recorder recorder;

        // ── State Machine properties for RL / External environment ────────────────
        public bool IsGameOver { get; private set; }
        public List<PlayerChoice> CurrentChoices { get; private set; } = new();
        private Action<int>? pendingChoiceResolver;

        private bool finalRound = false;
        private int finalRoundTurnsLeft = 0;
        private int consecutivePasses = 0;

        public int TurnNumber { get; private set; } = 0;

        // ── Actions ───────────────────────────────────────────────────────────────
        private readonly GameAction[] allGameActions =
        {
            BuildTrainStationGA.Instance,
            ClaimRouteGA.Instance,
            DrawCardsGA.Instance,
            DrawTicketsGA.Instance,
        };

        // ── Constructor ──────────────────────────────────────────────────────────
        public GameManager(List<Player> agents, Random rng, GameMode gameMode = GameMode.Live, string? recordingFullPath = null)
        {
            Debug.Assert(rng != null, "We have to provide rng so that games can be recorded in deterministic way");
            //TODO: temp workaround, so agent can play multiple games while learning 
            //if (Instance != null)
                //throw new InvalidOperationException("GameManager instance already exists.");
            
            Instance = this;

            GameMode = gameMode;
            Rng = rng;

            recorder = new Recorder(recordingFullPath ?? Path.GetTempFileName(), GameMode);


            // Assign player colours in order
            var colours = Enum.GetValues<PlayerColor>();
            Players = agents;
            for (int i = 0; i < agents.Count; i++)
                agents[i] = new Player(agents[i].InputFunc, colours[i % colours.Length]);
            Players = agents;
            CurrentPlayer = Players[0];

            // Build map (must come before deck init so City objects are shared)
            MapDefinition.Build();
            Cities = MapDefinition.Cities.Values.ToList();
            Routes = MapDefinition.Routes.ToList();

            // Build decks — share the same Rng for reproducibility
            LongTicketsDeck = new CardDeck<TicketCard>(MapDefinition.BuildLongRouteTickets(), Rng);
            TicketsDeck = new CardDeck<TicketCard>(MapDefinition.BuildRegularTickets(), Rng);
            TrainsDeck = new CardDeck<TrainCard>(DecksInitialization.GetInitialTrainCards(), Rng);
            UsedCardsDeck = new CardDeck<TrainCard>(new List<TrainCard>(), Rng);
        }

        // ── Gym Environment Entry Point (Replaces Start() and Setup()) ───────────
        public void BeginGame()
        {
            IsGameOver = false;
            finalRound = false;
            finalRoundTurnsLeft = 0;
            consecutivePasses = 0;
            TurnNumber = 0;

            // 1. Deal 4 train cards to each player
            foreach (var player in Players)
                for (int i = 0; i < 4; i++)
                    DrawFromMainDeckToHand(player);

            // 2. Open the face-up market
            RefillFaceUpCards();

            // 3. Deal 1 long-route ticket to each player (kept automatically)
            foreach (var player in Players)
            {
                var longTicket = LongTicketsDeck.DrawCard();
                if (longTicket != null)
                    player.TicketsHand.Add(longTicket);
            }

            // 4. Start the async/callback-based setup for regular tickets
            RunSetupTicketSelection(0);
        }

        // ── Gym Environment Step ──────────────────────────────────────────────────
        public void Step(int choiceIndex)
        {
            if (IsGameOver) return;

            if (choiceIndex < 0 || choiceIndex >= CurrentChoices.Count)
                throw new ArgumentOutOfRangeException(nameof(choiceIndex), "Invalid choice index.");

            if (recorder.Mode == RecorderMode.Record)
                recorder.RecordPlayerChoice(choiceIndex);

            // Fetch the current callback, clear the state, and execute it
            var resolver = pendingChoiceResolver;
            pendingChoiceResolver = null;
            CurrentChoices.Clear();

            resolver?.Invoke(choiceIndex);

            if (Connection.Enabled)
                Connection.SendGameStateUpdate(ExportGameState());
        }

        public void ReplayStep()
        {
            Debug.Assert(recorder.Mode == RecorderMode.Replay, "Can be called only in replay mode gameplay.");
            if (IsGameOver) return;

            int choiceIndex = recorder!.ReadNextChoice();

            if (choiceIndex < 0 || choiceIndex >= CurrentChoices.Count)
                throw new ArgumentOutOfRangeException(nameof(choiceIndex), "Invalid choice index.");

            // Is it fine as is?
            {
                // Fetch the current callback, clear the state, and execute it
                var resolver = pendingChoiceResolver;
                pendingChoiceResolver = null;
                CurrentChoices.Clear();

                resolver?.Invoke(choiceIndex);
            }
        }

        // ── Event-Driven Game Loop ────────────────────────────────────────────────
        private void RunSetupTicketSelection(int playerIndex)
        {
            // If all players have selected their initial tickets, start the real game
            if (playerIndex >= Players.Count)
            {
                CurrentPlayer = Players[0];
                StartTurn();
                return;
            }

            CurrentPlayer = Players[playerIndex];
            DealTicketsToPlayer(CurrentPlayer, count: 3, minKeep: 1, returnToBottom: false, onDone: () =>
            {
                RunSetupTicketSelection(playerIndex + 1); // Move to the next player
            });
        }

        private void StartTurn()
        {
            // Check for final round conclusion
            if (finalRound && finalRoundTurnsLeft <= 0)
            {
                FinishGame();
                return;
            }

            List<GameAction> available = GetAvailableActions();

            // Stalled game (decks empty, nothing claimable): the player passes.
            // If every player has to pass in a row, nobody can ever act again -> end the game.
            if (available.Count == 0)
            {
                consecutivePasses++;
                Console.WriteLine($"  {CurrentPlayer} has no legal action and passes.");
                if (consecutivePasses >= Players.Count)
                    FinishGame();
                else
                    EndTurn();
                return;
            }
            consecutivePasses = 0;
            var choices = available.Select(a => new PlayerChoice(a, a.Name)).ToList();

            SetPendingChoices(choices, idx =>
            {
                available[idx].Execute(CurrentPlayer);

                // If the executed action was synchronous and didn't suspend the game 
                // for sub-choices (like PaymentOptions), end the turn immediately.
                if (pendingChoiceResolver == null)
                {
                    EndTurn();
                }
            });
        }

        private void FinishGame()
        {
            if (recorder.Mode == RecorderMode.Record)
                recorder.SaveRecording();

            IsGameOver = true;
            CurrentChoices = new();
            pendingChoiceResolver = null;
            CalculateFinalScores();
            AnnounceWinner();
        }

        public void EndTurn()
        {
            // Check end-game trigger (trains <= 2 at the END of a turn)
            if (!finalRound && CurrentPlayer.TrainsRemaining <= 2)
            {
                finalRound = true;
                finalRoundTurnsLeft = Players.Count;
                Console.WriteLine($"\n*** {CurrentPlayer} has {CurrentPlayer.TrainsRemaining} trains left — final round begins! ***\n");
            }

            if (finalRound)
                finalRoundTurnsLeft--;

            // Advance to next player
            int nextIdx = (Players.IndexOf(CurrentPlayer) + 1) % Players.Count;
            CurrentPlayer = Players[nextIdx];
            TurnNumber++;

            StartTurn();
        }

        // ── Choice Suspension Mechanism ───────────────────────────────────────────
        public void SetPendingChoices(List<PlayerChoice> choices, Action<int> onResolved)
        {
            CurrentChoices = choices;
            pendingChoiceResolver = onResolved;
        }

        private List<GameAction> GetAvailableActions()
        {
            return allGameActions
                .Where(a => a.CanExecute(CurrentPlayer))
                .ToList();
        }

        // ── Flattened Ticket drawing helper (RL-friendly combinatorics) ───────────
        public void DealTicketsToPlayer(Player player, int count = 3, int minKeep = 1, bool returnToBottom = true, Action? onDone = null)
        {
            var drawn = new List<TicketCard>();
            for (int i = 0; i < count; i++)
            {
                var t = TicketsDeck.DrawCard();
                if (t != null) drawn.Add(t);
            }

            // If deck is empty, immediately proceed
            if (drawn.Count == 0)
            {
                if (onDone != null) onDone();
                else EndTurn();
                return;
            }

            var choices = new List<PlayerChoice>();
            var choiceCallbacks = new List<Action>();
            int totalCombos = 1 << drawn.Count; // 2^count combinations

            // Generate all valid keep/discard combinations
            for (int mask = 1; mask < totalCombos; mask++)
            {
                var kept = new List<TicketCard>();
                var discarded = new List<TicketCard>();

                for (int i = 0; i < drawn.Count; i++)
                {
                    if ((mask & (1 << i)) != 0) kept.Add(drawn[i]);
                    else discarded.Add(drawn[i]);
                }

                if (kept.Count < minKeep) continue;

                string desc = "Keep tickets: " + string.Join(" & ", kept.Select(t => $"{t.Origin.Name}-{t.Destination.Name}"));
                choices.Add(new PlayerChoice(kept, desc));

                choiceCallbacks.Add(() =>
                {
                    foreach (var t in kept)
                        player.TicketsHand.Add(t);

                    if (returnToBottom)
                        foreach (var t in discarded)
                            TicketsDeck.AddOnBottom(t);

                    if (onDone != null) onDone();
                    else EndTurn();
                });
            }

            SetPendingChoices(choices, idx => choiceCallbacks[idx]());
        }

        // ── Card draw helpers ─────────────────────────────────────────────────────

        /// <summary>
        /// Draws one card from the main deck (reshuffles discard pile if the deck is empty).
        /// Returns null only if no cards exist anywhere.
        /// </summary>
        public TrainCard? DrawFromMainDeck()
        {
            if (TrainsDeck.DeckSize == 0 && UsedCardsDeck.DeckSize > 0)
                TrainsDeck.ReshuffleFrom(UsedCardsDeck);

            return TrainsDeck.DrawCard();
        }

        private void DrawFromMainDeckToHand(Player player)
        {
            var card = DrawFromMainDeck();
            if (card != null) player.TrainsHand.Add(card);
        }

        /// <summary>
        /// Ensures all 5 face-up slots are filled, then enforces the
        /// "3-of-5 are locomotives → discard all 5 and redraw" rule until stable.
        /// </summary>
        public void RefillFaceUpCards()
        {
            for (int i = 0; i < 5; i++)
                if (FaceUpCards[i] == null)
                    FaceUpCards[i] = DrawFromMainDeck();

            EnforceLocomotiveRule();
        }

        public void EnforceLocomotiveRule()
        {
            // Without a cap this loops forever when the deck + discard pile hold mostly
            // locomotives (players hoarding colored cards) - the training "freeze".
            int attempts = 0;
            while (FaceUpCards.Count(c => c?.IsLocomotive == true) >= 3)
            {
                if (++attempts > 3)
                    break; // not enough colored cards left: keep the market as it is
                foreach (var card in FaceUpCards)
                    if (card != null) UsedCardsDeck.AddOnBottom(card);

                for (int i = 0; i < 5; i++)
                    FaceUpCards[i] = DrawFromMainDeck();
            }
        }

        // ── Route query helpers ───────────────────────────────────────────────────

        /// <summary>
        /// Returns routes the current player can legally claim on their next turn.
        /// Filters: unclaimed, player has trains, no sibling already claimed by player,
        /// 2-3 player double-route exclusion, and affordability.
        /// </summary>
        public List<Route> GetClaimableRoutes(Player player)
        {
            return Routes.Where(r =>
            {
                if (r.IsClaimed) return false;
                if (player.TrainsRemaining < r.Length) return false;

                // Player can't claim both routes in a double-route
                if (r.Sibling != null && r.Sibling.ClaimedBy == player) return false;

                // 2-3 player game: second route closes when first is taken
                if (r.Sibling != null && Players.Count <= 3 && r.Sibling.IsClaimed) return false;

                // Affordable?
                return PaymentPlanner.CanAfford(player.TrainsHand, r.Length, r.Color, r.LocomotivesNeeded);
            }).ToList();
        }

        public readonly struct CurrentScoreBreakdown
        {
            public int RoutePoints { get; init; }
            public int TicketNet { get; init; }
            public int StationBonus { get; init; }
            public int Total => RoutePoints + TicketNet + StationBonus;
        }

        public CurrentScoreBreakdown GetCurrentScoreBreakdown(Player player)
        {
            return new CurrentScoreBreakdown
            {
                RoutePoints  = player.Score, // claimed routes only, until final scoring
                TicketNet    = Scorer.ScoreTickets(player, Players, Routes),
                StationBonus = player.StationsRemaining * 4,
            };
        }

        /// <summary>
        /// Route points + ticket net + unused stations.
        /// Does not include European Express. Does not mutate player.Score.
        /// Equivalent to "if the game ended now, except longest-path bonus".
        /// </summary>
        public int CalculateCurrentScore(Player player) => GetCurrentScoreBreakdown(player).Total;

        // ── End-game scoring ──────────────────────────────────────────────────────
        private void CalculateFinalScores()
        {
            Console.WriteLine("\n═══ FINAL SCORING ═══\n");

            foreach (var player in Players)
            {
                var b = GetCurrentScoreBreakdown(player);

                Console.WriteLine($"  {player}");
                Console.WriteLine($"    routes:         {b.RoutePoints,4}");
                Console.WriteLine($"    tickets:        {(b.TicketNet >= 0 ? "+" : "")}{b.TicketNet}");
                Console.WriteLine($"    unused stations:{b.StationBonus,4}  ({player.StationsRemaining} × 4)");
                Console.WriteLine($"    subtotal:       {b.Total,4}  (excludes European Express)");

                player.Score = b.Total;
            }

            var longestPaths = Scorer.FindLongestPaths(Players);
            int maxPath = longestPaths.Values.Max();
            if (maxPath > 0)
            {
                var winners = longestPaths.Where(kv => kv.Value == maxPath).Select(kv => kv.Key).ToList();
                Console.WriteLine($"\n  Longest path: {maxPath} cars");
                foreach (var w in winners)
                {
                    w.Score += 10;
                    Console.WriteLine($"  ★ {w} gets European Express bonus (+10 pts) — path length {maxPath}");
                }
            }
        }

        private void AnnounceWinner()
        {
            Console.WriteLine("\n═══ FINAL SCORES ═══");
            foreach (var p in Players.OrderByDescending(p => p.Score))
                Console.WriteLine($"  {p}: {p.Score} pts  " +
                    $"(tickets completed: {Scorer.CompletedTicketCount(p)} / {p.TicketsHand.Count})");

            var winner = Scorer.DetermineWinner(Players, Routes);
            Console.WriteLine($"\n🏆 Winner: {winner}");
        }

        public float[] GetGameStateVector(Player observer)
        {
            var obs = new List<float>();

            // ── 1. AGENT RESOURCES (Normalized to 0.0 - 1.0) ────────────────────
            obs.Add(observer.TrainsRemaining / 45f);
            obs.Add(observer.StationsRemaining / 3f);
            obs.Add(observer.Score / 150f); // 150 is an arbitrary high score in the game

            // Cards in hand (count each of the 9 colors including Locomotives, divided by max 110 cards)
            var handMap = Utils.GetCardsColorMap(observer.TrainsHand);
            foreach (TrainColor c in Enum.GetValues<TrainColor>())
            {
                if (c == TrainColor.Wild) continue; // Wild is the color of gray routes, not cards

                int count = c == TrainColor.Locomotive
                    ? observer.TrainsHand.Count(tc => tc.IsLocomotive)
                    : observer.TrainsHand.Count(tc => tc.Color == c && !tc.IsLocomotive);

                obs.Add(count / 110f);
            }

            // ── 2. OWNED TICKETS (One-Hot Encoding) ────────────────────────────
            // Array of zeros and ones for each of the 46 tickets in the game (1 = owned, 0 = not owned)
            foreach (var ticketDef in MapDefinition.AllTickets)
            {
                bool hasTicket = observer.TicketsHand.Any(t =>
                    t.Origin.Name == ticketDef.Origin.Name &&
                    t.Destination.Name == ticketDef.Destination.Name);

                obs.Add(hasTicket ? 1f : 0f);
            }

            // ── 3. BOARD STATE (Routes) ───────────────────────────────────────────
            // Each route occupies 3 indices: (Is it empty?, Is it mine?, Is it enemy's?)
            foreach (var route in MapDefinition.Routes)
            {
                if (!route.IsClaimed)
                {
                    obs.Add(1f); obs.Add(0f); obs.Add(0f); // Empty
                }
                else if (route.ClaimedBy == observer)
                {
                    obs.Add(0f); obs.Add(1f); obs.Add(0f); // Mine
                }
                else
                {
                    obs.Add(0f); obs.Add(0f); obs.Add(1f); // Enemy
                }
            }

            // ── 4. CARD MARKET (Face-Up Cards) ─────────────────────────────────────
            var marketCounts = new Dictionary<TrainColor, int>();
            foreach (var card in FaceUpCards.Where(c => c != null))
            {
                marketCounts[card!.Color] = marketCounts.GetValueOrDefault(card.Color) + 1;
            }

            foreach (TrainColor c in Enum.GetValues<TrainColor>())
            {
                if (c == TrainColor.Wild) continue;
                int count = c == TrainColor.Locomotive
                    ? FaceUpCards.Count(tc => tc?.IsLocomotive == true)
                    : marketCounts.GetValueOrDefault(c, 0);

                obs.Add(count / 5f);
            }

            // ── 5. OPPONENTS (Summary info) ──────────────────────────────
            int maxOpponents = 4; // For games up to 5 players (4 opponents)
            int opponentsAdded = 0;

            foreach (var p in Players)
            {
                if (p == observer) continue; // Skip ourselves

                obs.Add(p.TrainsRemaining / 45f);
                obs.Add(p.StationsRemaining / 3f);
                obs.Add(p.TrainsHand.Count / 110f); // Card count (we don't know the colors, it's a secret!)
                obs.Add(p.TicketsHand.Count / 46f); // Ticket count
                obs.Add(p.Score / 150f);

                opponentsAdded++;
            }

            // Pad with zeros if playing with fewer than 5 players
            while (opponentsAdded < maxOpponents)
            {
                obs.AddRange(new float[] { 0f, 0f, 0f, 0f, 0f });
                opponentsAdded++;
            }

            return obs.ToArray();
        }

        public GameState ExportGameState(string lastActionDescription = "")
        {
            var state = new GameState
            {
                TurnNumber = this.TurnNumber,
                CurrentPlayerIndex = this.Players.IndexOf(this.CurrentPlayer),
                IsGameOver = this.IsGameOver,
                IsLastRound = this.finalRound,
                LastAction = lastActionDescription,

                TrainCardDeckCount = this.TrainsDeck.DeckSize,
                TrainCardDiscardCount = this.UsedCardsDeck.DeckSize,
                TicketDeckCount = this.TicketsDeck.DeckSize,
                FaceUpCards = this.FaceUpCards
                    .Select(card => card == null
                        ? -1
                        : (card.IsLocomotive ? (int)TrainColor.Locomotive : (int)card.Color))
                    .ToList()
            };

            var keyOccurrences = new Dictionary<string, int>();

            for (int i = 0; i < this.Routes.Count; i++)
            {
                var route = this.Routes[i];
                string cityA = route.Origin.Name;
                string cityB = route.Destination.Name;

                string pair = string.CompareOrdinal(cityA, cityB) < 0
                    ? $"{cityA}_{cityB}"
                    : $"{cityB}_{cityA}";

                string baseKey = $"{pair}_{route.Color}";
                int occurrence = keyOccurrences.GetValueOrDefault(baseKey, 0);
                keyOccurrences[baseKey] = occurrence + 1;

                if (route.IsClaimed && route.ClaimedBy != null)
                {
                    state.ClaimedRoutes.Add(new ClaimedRouteDto
                    {
                        RouteId = i,
                        RouteKey = $"{baseKey}_{occurrence}",
                        OwnerPlayerIndex = this.Players.IndexOf(route.ClaimedBy)
                    });
                }
            }

            for (int i = 0; i < this.Cities.Count; i++)
            {
                var city = this.Cities[i];
                if (city.StationOwner != null)
                {
                    state.BuiltStations.Add(new StationDto
                    {
                        CityId = i,
                        CityName = "City_"+city.Name,
                        OwnerPlayerIndex = this.Players.IndexOf(city.StationOwner)
                    });
                }
            }

            int colorCount = Enum.GetValues<TrainColor>().Length;

            for (int i = 0; i < this.Players.Count; i++)
            {
                var p = this.Players[i];

                var cardCounts = new int[colorCount];
                foreach (var card in p.TrainsHand)
                {
                    int colorIdx = card.IsLocomotive ? (int)TrainColor.Locomotive : (int)card.Color;
                    cardCounts[colorIdx]++;
                }

                var playerDto = new PlayerStateDto
                {
                    PlayerIndex = i,
                    Name = p.ToString() ?? $"Player {i}",
                    Score = p.Score,
                    RemainingTrains = p.TrainsRemaining,
                    RemainingStations = p.StationsRemaining,
                    TrainCardCounts = cardCounts.ToList(),
                    Tickets = p.TicketsHand.Select((t, idx) => new TicketDto
                    {
                        TicketId = idx,
                        FromCityId = this.Cities.IndexOf(t.Origin),
                        ToCityId = this.Cities.IndexOf(t.Destination),
                        FromCityName = t.Origin.Name,
                        ToCityName = t.Destination.Name,
                        Points = t.Points,          
                        IsCompleted = false
                    }).ToList()
                };

                state.Players.Add(playerDto);
            }

            return state;
        }

    }
}