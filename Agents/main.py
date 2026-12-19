"""
Ticket to Ride Europe – Python agent harness
=============================================

Uses pythonnet (coreclr) to load the compiled CoreEngine DLL.
"""

from __future__ import annotations

import heapq
import json
import random
import os
import numpy as np
import gymnasium as gym

# ── Load .NET runtime ─────────────────────────────────────────────────────────
from pythonnet import load
load("coreclr")

import clr

DLL_PATH = r"..\Core\CoreEngine\bin\Debug\net10.0\CoreEngine"
RECORDING_PATH = r"..\recording.txt"
clr.AddReference(DLL_PATH)

from CoreEngine.Game import GameManager, GameMode, Player, PlayerChoiceDelegate, Connection, Scorer  # type: ignore
from CoreEngine import PlayerColor
from System.Collections.Generic import List  # type: ignore
from System import Random as DotNetRandom  # type: ignore
from System import Console  # type: ignore
from System.IO import TextWriter  # type: ignore

# ── RL Imports ────────────────────────────────────────────────────────────────
from sb3_contrib import MaskablePPO
from sb3_contrib.common.wrappers import ActionMasker
from stable_baselines3.common.callbacks import BaseCallback, CheckpointCallback

# Transcript-inspired opponents. Keep heuristic_agents.py beside this script.
from heuristic_agents import (
    hoard_and_finish_agent, fast_builder_agent, pure_hoarder_agent, reset_agent_clock
)

# Used by training-mode fast-forwarding; vary opponents to reduce policy overfit.
HEURISTIC_OPPONENTS = (hoard_and_finish_agent, fast_builder_agent)

MAX_POSSIBLE_ACTIONS = 100

# ── Reward settings ───────────────────────────────────────────────────────────
# The reward is "final score" + potential-based shaping (Ng et al. 1999):
#   r_t = GAMMA * phi(s_t+1) - phi(s_t),   phi(terminal) = 0
# The shaping telescopes away over an episode, so it guides learning without changing
# what is optimal: in the end only the final score / win counts. Crucially a fresh ticket
# has potential 0 (not -points as before), so drawing tickets is no longer punished
# immediately; it pays off as soon as the agent builds towards it, and costs points at
# the end only if it stays incomplete.
GAMMA = 0.995                # must match PPO gamma; games are long (~100-300 agent decisions)
SCORE_SCALE = 50.0           # 1.0 reward ~= 50 game points
TICKET_PROGRESS_MAX = 0.95   # share of a ticket's points paid (as potential) before it is complete
ON_TICKET_ROUTE_BONUS = 0.10 # immediate bonus (~5 pts) for claiming a route on a ticket path
TICKET_DONE_BONUS = 0.25     # immediate milestone bonus (~12.5 pts) when a ticket finishes
UNCOMPLETED_PENALTY = 0.75   # extra terminal penalty multiplier on unfinished ticket points
CARD_POTENTIAL = 0.15        # potential of a full hand; tiny, just enough to make drawing non-zero
CARD_POTENTIAL_CAP = 12      # cards beyond this are worth nothing -> no endless hoarding
# Terminal outcome: own score dominates, so "win because the opponents went negative" is not enough.
OWN_SCORE_WEIGHT = 2.0       # own final score counts double (= score / 25)
MARGIN_WEIGHT = 0.5          # margin vs. best opponent, clipped to +-1 before weighting
WIN_BONUS = 0.25
STALL_PENALTY = 1.0          # game had to be aborted (nobody ended it)
MAX_AGENT_STEPS = 1000       # agent decisions per game before the game is aborted
MAX_OPPONENT_ACTIONS = 3000  # opponent decisions between two agent decisions before abort
INF = float("inf")

# ── Observation: base engine vector + "which menu am I in" + per-choice descriptors ──
# Every decision is "pick index k of CurrentChoices" and the meaning of k changes per menu,
# so without these features the policy cannot know what an action does.
N_PHASES = 7
PHASE_TOP, PHASE_TICKET_KEEP, PHASE_ROUTE, PHASE_PAYMENT, PHASE_DRAW, PHASE_STATION, PHASE_OTHER = range(N_PHASES)
N_TICKET_SLOTS = 6           # per held ticket: points, done, remaining distance, blocked
BASE_OBS_SIZE = 390
# The engine divides hand/opponent counts by 110 (total cards), so 5 red cards = 0.045 and the
# network barely sees its hand. These slices of the base vector are rescaled to useful ranges.
HAND_SLICE = slice(3, 12)          # own cards per color (9 colors incl. locomotive), /110
OPP_BLOCK_START = BASE_OBS_SIZE - 20  # 4 opponents x (trains, stations, cards/110, tickets/46, score)
HAND_RESCALE = 110 / 12            # -> 12 cards of a color = 1.0
OPP_CARDS_RESCALE = 110 / 40       # -> 40 cards in hand = 1.0
OPP_TICKETS_RESCALE = 46 / 8       # -> 8 tickets = 1.0
OBS_SIZE = BASE_OBS_SIZE + N_PHASES + 2 * MAX_POSSIBLE_ACTIONS + 4 * N_TICKET_SLOTS

# ── Opponents curriculum ──────────────────────────────────────────────────────
# Each opponent move is the heuristic move with probability `opp_skill`, else a random legal
# move. Pure random opponents were exploitable by doing nothing, pure heuristics were too
# strong to ever win, so skill starts low and is raised whenever the agent wins often enough.
# Ticket decisions are always heuristic: random ticket hoarding drove opponents to large
# negative scores, which let a passive agent "win" with ~0 points.
OPP_SKILL_START = 0.3
OPP_SKILL_STEP = 0.1
CURRICULUM_WINDOW = 200      # episodes
CURRICULUM_WIN_RATE = 0.55
CURRICULUM_MIN_SCORE = 40    # ...and the agent must also score this much on average

# ── Logging ───────────────────────────────────────────────────────────────────
# "minimal": one summary line every LOG_EVERY_GAMES games + TensorBoard metrics (game/*).
# "debug":   additionally one line per game, and the full engine log + agent choices of
#            every DEBUG_FULL_GAME_EVERY-th game.
LOG_LEVEL = "minimal"
LOG_EVERY_GAMES = 20
DEBUG_FULL_GAME_EVERY = 200
ROUTE_POINTS = {1: 1, 2: 2, 3: 4, 4: 7, 6: 15, 8: 21}
ACTION_KINDS = (("draw train cards", "draw"), ("claim route", "claim"),
                ("draw destination tickets", "tickets"), ("build train station", "station"))


# ── Helper for SB3 Action Masking ─────────────────────────────────────────────
def mask_fn(env: gym.Env) -> np.ndarray:
    return env.unwrapped._get_info()["action_mask"]


class TicketToRideEnv(gym.Env):
    def __init__(self, training_mode: bool = False, rl_agent_idx: int = 0, opp_skill: float = 1.0):
        super().__init__()
        self.training_mode = training_mode
        self.rl_agent_idx = rl_agent_idx
        self.opp_skill = opp_skill

        self.action_space = gym.spaces.Discrete(MAX_POSSIBLE_ACTIONS)

        self.observation_space = gym.spaces.Box(low=0, high=1, shape=(OBS_SIZE,), dtype=np.float32)

        self.gm = None
        self._opp_policies = {}
        self._phi = 0.0
        self._agent_steps = 0
        self._episodes = 0
        self._stats = {}
        self.engine_out = None     # set by train_loop: real Console.Out, used for full debug games
        self._verbose_game = False

    # ── Board graph (for ticket distances) ───────────────────────────────────
    def _build_graph(self):
        """Static data per game: route endpoints/lengths, adjacency and double-route siblings."""
        self._routes = list(self.gm.Routes)
        self._edges = []                       # (city_a, city_b, length) per route index
        self._adj = {}                         # city -> [(other_city, route_idx)]
        pairs = {}
        for i, r in enumerate(self._routes):
            a, b = str(r.Origin.Name), str(r.Destination.Name)
            self._edges.append((a, b, int(r.Length)))
            self._adj.setdefault(a, []).append((b, i))
            self._adj.setdefault(b, []).append((a, i))
            pairs.setdefault(frozenset((a, b)), []).append(i)
        self._siblings = [[j for j in pairs[frozenset(e[:2])] if j != i] for i, e in enumerate(self._edges)]
        self._empty_costs = [e[2] for e in self._edges]
        self._base_dist_cache = {}

    def _route_costs(self):
        """Trains still needed per route for the RL player: 0 = own, inf = unusable."""
        me = self.rl_agent_idx
        few_players = int(self.gm.Players.Count) <= 3
        owners = []
        for r in self._routes:
            owner = r.ClaimedBy
            owners.append(-1 if owner is None else int(self.gm.Players.IndexOf(owner)))
        costs = []
        for i, owner in enumerate(owners):
            if owner == me:
                costs.append(0)
            elif owner != -1:
                costs.append(INF)
            elif any(owners[j] == me or (few_players and owners[j] != -1) for j in self._siblings[i]):
                costs.append(INF)  # double route closed (or we own the parallel one: cost 0 there)
            else:
                costs.append(self._edges[i][2])
        return costs

    def _dijkstra(self, src, costs):
        dist = {src: 0}
        heap = [(0, src)]
        while heap:
            d, city = heapq.heappop(heap)
            if d > dist.get(city, INF):
                continue
            for other, i in self._adj.get(city, ()):
                nd = d + costs[i]
                if nd < dist.get(other, INF):
                    dist[other] = nd
                    heapq.heappush(heap, (nd, other))
        return dist

    def _base_dist(self, a, b):
        key = (a, b)
        if key not in self._base_dist_cache:
            self._base_dist_cache[key] = self._dijkstra(a, self._empty_costs).get(b, INF)
        return self._base_dist_cache[key]

    def _ticket_status(self, ticket, costs):
        """(points, remaining trains needed, distance on an empty board, dist-from-a, dist-from-b)."""
        a, b = str(ticket.Origin.Name), str(ticket.Destination.Name)
        da = self._dijkstra(a, costs)
        db = self._dijkstra(b, costs)
        return int(ticket.Points), da.get(b, INF), self._base_dist(a, b), da, db

    def _refresh_tickets(self):
        """Recomputes the RL player's ticket progress; used by both reward and observation."""
        player = self.gm.Players[self.rl_agent_idx]
        self._costs = self._route_costs()
        self._tickets = [self._ticket_status(t, self._costs) for t in player.TicketsHand]

    @staticmethod
    def _ticket_progress(remaining, base):
        if remaining == 0:
            return 1.0
        if remaining == INF or base <= 0:
            return 0.0
        return TICKET_PROGRESS_MAX * max(0.0, 1.0 - remaining / base)

    def _potential(self) -> float:
        player = self.gm.Players[self.rl_agent_idx]
        tickets = sum(p * self._ticket_progress(rem, base) for p, rem, base, _, _ in self._tickets)
        hand = min(int(player.TrainsHand.Count), CARD_POTENTIAL_CAP) / CARD_POTENTIAL_CAP
        stations = int(player.StationsRemaining) * 4
        return (int(player.Score) + stations + tickets) / SCORE_SCALE + CARD_POTENTIAL * hand

    # ── Gym API ──────────────────────────────────────────────────────────────
    def reset(self, seed=None, options=None):
        current_seed = seed if seed is not None else random.randint(0, 10000)

        cs_agents = List[Player]()
        cs_agents.Add(Player(None, PlayerColor(0)))
        cs_agents.Add(Player(None, PlayerColor(1)))
        cs_agents.Add(Player(None, PlayerColor(2)))

        # Here we can change it to Record/Replay
        self.gm = GameManager(cs_agents, DotNetRandom(current_seed), GameMode.Live, RECORDING_PATH)

        self.gm.BeginGame()
        reset_agent_clock(self.gm)
        self._build_graph()
        self._agent_steps = 0
        self._episodes += 1
        self._stats = {"draw": 0, "claim": 0, "tickets": 0, "station": 0, "claimed_lengths": []}
        self._verbose_game = (self.engine_out is not None and LOG_LEVEL == "debug"
                              and self._episodes % DEBUG_FULL_GAME_EVERY == 0)
        if self.engine_out is not None:
            Console.SetOut(self.engine_out if self._verbose_game else TextWriter.Null)
            if self._verbose_game:
                print(f"\n===== DEBUG GAME {self._episodes} (agent = player {self.rl_agent_idx}) =====")

        # Stable heuristic per opponent for the whole game, alternating styles.
        others = [i for i in range(int(self.gm.Players.Count)) if i != self.rl_agent_idx]
        offset = random.randrange(len(HEURISTIC_OPPONENTS))
        self._opp_policies = {idx: HEURISTIC_OPPONENTS[(n + offset) % len(HEURISTIC_OPPONENTS)]
                              for n, idx in enumerate(others)}

        # If agent is trained and is not the first player, first do other players steps
        if self.training_mode:
            self._fast_forward_to_rl_agent()

        self._refresh_tickets()
        self._phi = self._potential()
        return self._get_obs(), self._get_info()

    def _record_action(self, action: int):
        choice = self.gm.CurrentChoices[int(action)]
        desc = str(choice.Desc)
        if self._verbose_game:
            print(f"  >> AGENT: {desc}")
        value = choice.value
        if hasattr(value, "Origin") and hasattr(value, "Length"):
            self._stats["claimed_lengths"].append(int(value.Length))
            return
        name = str(getattr(value, "Name", desc)).lower()
        for key, kind in ACTION_KINDS:
            if key in name:
                self._stats[kind] += 1
                return

    def _player_breakdown(self, player, final: bool) -> dict:
        routes = sum(ROUTE_POINTS.get(int(r.Length), 0) for r in player.ClaimedRoutes)
        tickets = int(Scorer.ScoreTickets(player, self.gm.Players, self.gm.Routes))
        stations = int(player.StationsRemaining) * 4
        total = int(player.Score) if final else routes + tickets + stations
        return {"routes": routes, "ticket_net": tickets, "stations": stations,
                "express": total - routes - tickets - stations,
                "tickets_done": int(Scorer.CompletedTicketCount(player)),
                "tickets_held": int(player.TicketsHand.Count),
                "trains_left": int(player.TrainsRemaining)}

    def _episode_stats(self) -> dict:
        final = bool(self.gm.IsGameOver)
        players = list(self.gm.Players)
        me = self._player_breakdown(players[self.rl_agent_idx], final)
        opps = [self._player_breakdown(p, final) for i, p in enumerate(players) if i != self.rl_agent_idx]
        turns = max(1, sum(self._stats[k] for k in ("draw", "claim", "tickets", "station")))
        lengths = self._stats["claimed_lengths"]
        stats = {f"rl_{k}": v for k, v in me.items()}
        stats.update({f"opp_{k}": float(np.mean([o[k] for o in opps])) for k in me})
        stats.update({f"share_{k}": self._stats[k] / turns for k in ("draw", "claim", "tickets", "station")})
        stats["rl_turns"] = turns
        stats["rl_route_len"] = float(np.mean(lengths)) if lengths else 0.0
        return stats

    def step(self, action: int):
        self._record_action(action)
        player = self.gm.Players[self.rl_agent_idx]
        prev_completed = int(Scorer.CompletedTicketCount(player))

        # Check before stepping if the chosen action claims a route on an incomplete ticket path
        claimed_on_ticket = False
        if not self.gm.IsGameOver and 0 <= int(action) < self.gm.CurrentChoices.Count:
            val = self.gm.CurrentChoices[int(action)].value
            if hasattr(val, "Origin") and hasattr(val, "Length"):
                claimed_on_ticket = self._on_ticket_path(
                    str(val.Origin.Name), str(val.Destination.Name), int(val.Length)
                )

        # Advance the C# simulation by one step
        self.gm.Step(int(action))
        self._agent_steps += 1

        # If agent is trained, first do other players steps
        stalled = False
        if self.training_mode and not self.gm.IsGameOver:
            stalled = not self._fast_forward_to_rl_agent()
        stalled = stalled or (not self.gm.IsGameOver and self._agent_steps >= MAX_AGENT_STEPS)

        done = self.gm.IsGameOver or stalled
        self._refresh_tickets()

        info_extra = {}
        if not done:
            phi_next = self._potential()
            reward = GAMMA * phi_next - self._phi
            if claimed_on_ticket:
                reward += ON_TICKET_ROUTE_BONUS
            newly_completed = max(0, int(Scorer.CompletedTicketCount(player)) - prev_completed)
            reward += TICKET_DONE_BONUS * newly_completed
            self._phi = phi_next
        else:
            # phi(terminal) = 0: remove all shaping paid so far, pay the real outcome instead.
            # Final score already includes ticket +/- points, stations and the Express bonus.
            if self.gm.IsGameOver:
                scores = [int(p.Score) for p in self.gm.Players]
            else:  # aborted: score as if the game ended now
                scores = [int(self.gm.CalculateCurrentScore(p)) for p in self.gm.Players]
            own = scores[self.rl_agent_idx]
            opp_best = max(sc for i, sc in enumerate(scores) if i != self.rl_agent_idx)
            win = own > opp_best
            reward = -self._phi
            reward += OWN_SCORE_WEIGHT * own / SCORE_SCALE
            reward += MARGIN_WEIGHT * float(np.clip((own - opp_best) / 40.0, -1.0, 1.0))
            reward += WIN_BONUS if win else -WIN_BONUS
            uncompleted_pts = sum(p for p, rem, _, _, _ in self._tickets if rem > 0)
            reward -= UNCOMPLETED_PENALTY * (uncompleted_pts / SCORE_SCALE)
            if stalled:
                reward -= STALL_PENALTY
            self._phi = 0.0
            info_extra = {"rl_score": own, "opp_best": opp_best, "win": win, "stalled": stalled,
                          "stats": self._episode_stats()}
            if self._verbose_game:
                print(f"===== DEBUG GAME {self._episodes} END: {info_extra['stats']} =====\n")

        info = self._get_info()
        info.update(info_extra)
        # Aborted games are reported as terminated: there is no meaningful future to bootstrap.
        return self._get_obs(), float(reward), done, False, info

        info = self._get_info()
        info.update(info_extra)
        # Aborted games are reported as terminated: there is no meaningful future to bootstrap.
        return self._get_obs(), float(reward), done, False, info

    def _opponent_action(self, opp_idx: int) -> int:
        choices = self.gm.CurrentChoices
        count = int(choices.Count)
        policy = self._opp_policies.get(opp_idx, hoard_and_finish_agent)
        descs = [str(choices[i].Desc).lower() for i in range(count)]
        ticket_menu = all(d.startswith("keep tickets:") for d in descs)
        if not ticket_menu and random.random() >= self.opp_skill:
            allowed = [i for i, d in enumerate(descs) if "draw destination tickets" not in d]
            if allowed:
                return random.choice(allowed)
        # Heuristics read the engine directly; building obs/info for them is wasted time.
        return max(0, min(int(policy(None, None, self.gm)), count - 1))

    def _fast_forward_to_rl_agent(self) -> bool:
        """Plays opponents until it is the RL agent's turn. False if the game got stuck."""
        for _ in range(MAX_OPPONENT_ACTIONS):
            if self.gm.IsGameOver:
                return True
            opp_idx = int(self.gm.Players.IndexOf(self.gm.CurrentPlayer))
            if opp_idx == self.rl_agent_idx:
                return True
            if self.gm.CurrentChoices.Count == 0:
                return False  # should not happen with the engine's pass rule; abort the game
            self.gm.Step(self._opponent_action(opp_idx))
        return False

    def _get_obs(self):
        rl_player = self.gm.Players[self.rl_agent_idx]
        state_array = self.gm.GetGameStateVector(rl_player)
        base = np.array(list(state_array), dtype=np.float32)
        base[HAND_SLICE] *= HAND_RESCALE
        base[OPP_BLOCK_START + 2::5] *= OPP_CARDS_RESCALE
        base[OPP_BLOCK_START + 3::5] *= OPP_TICKETS_RESCALE
        np.clip(base, 0.0, 1.0, out=base)
        return np.concatenate([base, self._menu_features(rl_player), self._ticket_features()])

    def _ticket_features(self) -> np.ndarray:
        feats = np.zeros((N_TICKET_SLOTS, 4), dtype=np.float32)
        ranked = sorted(self._tickets, key=lambda t: -t[0])[:N_TICKET_SLOTS]
        for k, (points, remaining, _, _, _) in enumerate(ranked):
            feats[k] = (min(points / 25.0, 1.0),
                        1.0 if remaining == 0 else 0.0,
                        0.0 if remaining == INF else min(remaining / 45.0, 1.0),
                        1.0 if remaining == INF else 0.0)
        return feats.ravel()

    def _menu_features(self, player) -> np.ndarray:
        """[phase one-hot] + [feature a per choice index] + [feature b per choice index]."""
        phase = np.zeros(N_PHASES, dtype=np.float32)
        fa = np.zeros(MAX_POSSIBLE_ACTIONS, dtype=np.float32)
        fb = np.zeros(MAX_POSSIBLE_ACTIONS, dtype=np.float32)
        if self.gm.IsGameOver or self.gm.CurrentChoices.Count == 0:
            phase[PHASE_OTHER] = 1.0
        else:
            self._fill_menu(player, phase, fa, fb)
        return np.concatenate([phase, fa, fb])

    def _on_ticket_path(self, a, b, length) -> bool:
        """Is route a-b on a shortest remaining path of an incomplete, reachable ticket?"""
        for _, remaining, _, da, db in self._tickets:
            if remaining in (0, INF):
                continue
            if da.get(a, INF) + length + db.get(b, INF) == remaining or \
               da.get(b, INF) + length + db.get(a, INF) == remaining:
                return True
        return False

    def _fill_menu(self, player, phase, fa, fb):
        choices = self.gm.CurrentChoices
        n = min(int(choices.Count), MAX_POSSIBLE_ACTIONS)
        descs = [str(choices[i].Desc) for i in range(n)]
        values = [choices[i].value for i in range(n)]

        if all(d.lower().startswith("keep tickets:") for d in descs):
            # fa: points kept, fb: trains still needed to finish them (1 = hopeless)
            phase[PHASE_TICKET_KEEP] = 1.0
            trains_left = max(1, int(player.TrainsRemaining))
            for i, kept in enumerate(values):
                kept = list(kept)
                fa[i] = min(sum(int(t.Points) for t in kept) / 60.0, 1.0)
                need = sum(self._ticket_status(t, self._costs)[1] for t in kept)
                fb[i] = 1.0 if need == INF else min(need / trains_left, 1.0)
        elif all(hasattr(v, "Origin") and hasattr(v, "Length") for v in values):
            # fa: route points (halved if off-ticket), fb: lies on a shortest path of one of my tickets
            phase[PHASE_ROUTE] = 1.0
            for i, route in enumerate(values):
                length = int(route.Length)
                on_path = self._on_ticket_path(str(route.Origin.Name), str(route.Destination.Name), length)
                pts_norm = {1: 1, 2: 2, 3: 4, 4: 7, 6: 15, 8: 21}.get(length, length) / 21.0
                fa[i] = pts_norm if on_path else 0.5 * pts_norm
                fb[i] = 1.0 if on_path else 0.0
        elif any(v is None or hasattr(v, "Locomotives") for v in values):
            phase[PHASE_PAYMENT] = 1.0
            for i, v in enumerate(values):
                if v is None:  # tunnel "back out"
                    fb[i] = 1.0
                else:
                    fa[i] = min(int(v.Locomotives) / 4.0, 1.0)
        elif all(hasattr(v, "IsDeck") for v in values):
            # fa: deck 0.5 / locomotive 1 / color 0.25, fb: cards of that color already in hand
            phase[PHASE_DRAW] = 1.0
            hand = {}
            for card in player.TrainsHand:
                key = "locomotive" if card.IsLocomotive else str(card.Color).lower()
                hand[key] = hand.get(key, 0) + 1
            for i, draw in enumerate(values):
                if bool(draw.IsDeck):
                    fa[i] = 0.5
                    continue
                card = self.gm.FaceUpCards[int(draw.SlotIndex)]
                if card is None:
                    continue
                fa[i] = 1.0 if card.IsLocomotive else 0.25
                if not card.IsLocomotive:
                    fb[i] = min(hand.get(str(card.Color).lower(), 0) / 12.0, 1.0)
        elif all(d.lower().startswith("build station in ") for d in descs):
            phase[PHASE_STATION] = 1.0
            targets = set()
            for t in player.TicketsHand:
                targets.update((str(t.Origin.Name), str(t.Destination.Name)))
            for i, city in enumerate(values):
                fa[i] = 1.0 if str(city.Name) in targets else 0.0
        else:
            # Top-level action menu: encode the action type at each index.
            phase[PHASE_TOP] = 1.0
            kinds = (("draw train cards", 0.25), ("claim route", 0.5),
                     ("draw destination tickets", 0.75), ("build train station", 1.0))
            for i, v in enumerate(values):
                name = str(getattr(v, "Name", descs[i])).lower()
                for key, code in kinds:
                    if key in name:
                        fa[i] = code
                        break

    def _get_info(self):
        num_choices = self.gm.CurrentChoices.Count
        mask = np.zeros(MAX_POSSIBLE_ACTIONS, dtype=np.int8)
        if num_choices > 0:
            n = min(int(num_choices), MAX_POSSIBLE_ACTIONS)
            mask[:n] = 1
            # Only allow building a station if at least one incomplete ticket is completely blocked
            has_blocked_ticket = any(rem == INF for _, rem, _, _, _ in self._tickets)
            if not has_blocked_ticket:
                for i in range(n):
                    desc = str(self.gm.CurrentChoices[i].Desc).lower()
                    if "build train station" in desc and mask.sum() > 1:
                        mask[i] = 0
        else:
            mask[0] = 1  # game over: SB3 still asks for a mask; the action is ignored

        current_idx = self.gm.Players.IndexOf(self.gm.CurrentPlayer) if not self.gm.IsGameOver else -1

        return {
            "action_mask": mask,
            "current_player_idx": current_idx
        }

# Agents
def human_agent(obs, info, gm: GameManager) -> int:
    """Prints the available choices and prompts the user."""
    print(f"\n[Your turn: {gm.CurrentPlayer.Color}] :")

    choices = gm.CurrentChoices
    for i in range(choices.Count):
        print(f"  [{i}] {choices[i].Desc}")

    while True:
        try:
            idx = int(input(f"Enter choice (0–{choices.Count-1}): ").strip())
            if 0 <= idx < choices.Count:
                return idx
            print(f"  ✗ Must be between 0 and {choices.Count-1}.")
        except (ValueError, EOFError):
            print("  ✗ Enter an integer.")

def random_agent(obs, info, gm: GameManager) -> int:
    """Randomly choose one of an available action."""
    choices = gm.CurrentChoices
    idx = random.randrange(choices.Count)
    print(f"\n[Random agent {gm.CurrentPlayer.Color}] choose: {choices[idx].Desc}")
    return idx

def rl_agent(obs, info, gm: GameManager, model) -> int:
    """Neural network agent PPO."""
    # Mask of actions which cannot be executed
    action, _states = model.predict(obs, action_masks=info["action_mask"], deterministic=True)

    idx = int(action)
    print(f"\n[DRL Agent {gm.CurrentPlayer.Color}] choose: {gm.CurrentChoices[idx].Desc}")
    return idx


# ── Training Loop ─────────────────────────────────────────────────────────────
# Observation changed -> older models are incompatible (v2 would even load, with wrong inputs).
MODEL_NAME = "ppo_ticket_to_ride_v4"
CURRICULUM_FILE = MODEL_NAME + "_curriculum.json"
TOTAL_TIMESTEPS = 2_000_000


class OpponentCurriculum(BaseCallback):
    """Raises opponent skill when the recent win rate is high enough; logs game results."""

    def __init__(self, env: TicketToRideEnv):
        super().__init__()
        self.env = env
        self.results = []
        self.episodes = 0

    def _on_step(self) -> bool:
        for done, info in zip(self.locals["dones"], self.locals["infos"]):
            if not done or "win" not in info:
                continue
            self.episodes += 1
            self.results.append(info)
            self.results = self.results[-CURRICULUM_WINDOW:]
            if LOG_LEVEL == "debug":
                st = info["stats"]
                print(f"  game {self.episodes}: {'WIN ' if info['win'] else 'loss'} {info['rl_score']} vs "
                      f"{info['opp_best']} | routes {st['rl_routes']} tickets {st['rl_tickets_done']}/"
                      f"{st['rl_tickets_held']} ({st['rl_ticket_net']:+d}) trains left {st['rl_trains_left']} "
                      f"| turns {st['rl_turns']} draw {st['share_draw']:.2f} claim {st['share_claim']:.2f} "
                      f"tix {st['share_tickets']:.2f}")
            if self.episodes % LOG_EVERY_GAMES == 0:
                self._print_summary(self.results[-50:])
        if self.results:
            self.logger.record("game/win_rate", np.mean([r["win"] for r in self.results]))
            self.logger.record("game/rl_score", np.mean([r["rl_score"] for r in self.results]))
            self.logger.record("game/opp_best", np.mean([r["opp_best"] for r in self.results]))
            self.logger.record("game/opp_skill", self.env.opp_skill)
            for key in self.results[-1]["stats"]:
                self.logger.record(f"game/{key}", np.mean([r["stats"][key] for r in self.results]))
        if (len(self.results) >= CURRICULUM_WINDOW and self.env.opp_skill < 1.0
                and np.mean([r["win"] for r in self.results]) >= CURRICULUM_WIN_RATE
                and np.mean([r["rl_score"] for r in self.results]) >= CURRICULUM_MIN_SCORE):
            self.env.opp_skill = round(min(1.0, self.env.opp_skill + OPP_SKILL_STEP), 2)
            self.results = []
            print(f"📈 Opponents get stronger: skill = {self.env.opp_skill}")
            save_curriculum(self.env.opp_skill)
        return True

    def _print_summary(self, recent):
        def avg(key):
            return np.mean([r["stats"][key] for r in recent])
        print(f"[ep {self.episodes}] skill={self.env.opp_skill:.1f} "
              f"win={np.mean([r['win'] for r in recent]):.2f} "
              f"score={np.mean([r['rl_score'] for r in recent]):.1f} "
              f"opp={np.mean([r['opp_best'] for r in recent]):.1f} "
              f"stalled={np.mean([r['stalled'] for r in recent]):.2f}\n"
              f"    agent: routes {avg('rl_routes'):.1f} tickets {avg('rl_tickets_done'):.1f}/{avg('rl_tickets_held'):.1f} "
              f"net {avg('rl_ticket_net'):+.1f} express {avg('rl_express'):.1f} trains left {avg('rl_trains_left'):.1f} "
              f"route len {avg('rl_route_len'):.1f}\n"
              f"    opps:  routes {avg('opp_routes'):.1f} tickets {avg('opp_tickets_done'):.1f}/{avg('opp_tickets_held'):.1f} "
              f"net {avg('opp_ticket_net'):+.1f} trains left {avg('opp_trains_left'):.1f}\n"
              f"    agent turns {avg('rl_turns'):.0f}: draw {avg('share_draw'):.2f} claim {avg('share_claim'):.2f} "
              f"tickets {avg('share_tickets'):.2f} station {avg('share_station'):.2f}")


def load_curriculum() -> float:
    try:
        with open(CURRICULUM_FILE) as f:
            return float(json.load(f)["opp_skill"])
    except (OSError, ValueError, KeyError):
        return OPP_SKILL_START


def save_curriculum(skill: float):
    with open(CURRICULUM_FILE, "w") as f:
        json.dump({"opp_skill": skill}, f)


def train_loop():
    print("\n🚂 Starting Training Mode (Fast-Forwarding opponents)...")

    # Engine logging and the Unity UDP broadcast slow training down massively.
    engine_out = Console.Out
    Console.SetOut(TextWriter.Null)
    Connection.Enabled = False

    base_env = TicketToRideEnv(training_mode=True, rl_agent_idx=0, opp_skill=load_curriculum())
    base_env.engine_out = engine_out  # re-enabled for the full debug games only
    env = ActionMasker(base_env, mask_fn)

    model_path = MODEL_NAME + ".zip"

    if os.path.exists(model_path):
        print(f"🔄 Found existing model! Loading from '{model_path}'...")
        model = MaskablePPO.load(model_path, env=env, ent_coef=0.01, device="auto")
    else:
        print("✨ No saved model found. Creating a new neural network from scratch...")
        # Smaller, KL-limited updates: with lr 3e-4 / 10 epochs approx_kl was ~0.056 and
        # clip_fraction ~0.27, i.e. the policy jumped around instead of improving.
        model = MaskablePPO("MlpPolicy", env, verbose=1, learning_rate=1e-4, gamma=GAMMA,
                            n_steps=4096, batch_size=256, n_epochs=5, target_kl=0.02, ent_coef=0.01,
                            policy_kwargs=dict(net_arch=[256, 256]), device="auto")

    print(f"🧠 Starting training (opponent skill {base_env.opp_skill})...")

    callbacks = [OpponentCurriculum(base_env),
                 CheckpointCallback(save_freq=50_000, save_path="checkpoints", name_prefix=MODEL_NAME)]
    try:
        model.learn(total_timesteps=TOTAL_TIMESTEPS, reset_num_timesteps=False, callback=callbacks)
    except KeyboardInterrupt:
        print("⏹ Interrupted, saving...")
    finally:
        model.save(MODEL_NAME)
        save_curriculum(base_env.opp_skill)
        print(f"✅ Model saved as '{model_path}'")


# ── Evaluation / Play Loop ────────────────────────────────────────────────────
def game_loop():
    print("\n🚂 Starting Ticket to Ride Europe (Evaluation Mode)...\n")

    try:
        model = MaskablePPO.load(MODEL_NAME)
    except FileNotFoundError:
        print("No model file. Run train_loop() first!")
        return

    env = TicketToRideEnv(training_mode=False, rl_agent_idx=0)

    obs, info = env.reset(seed=42)  # Stały seed, żebyś mógł analizować grę
    done = False

    gm = env.gm

    print(f"\n🚂 Game started! RL Agent is {gm.Players[0].Color}. You are {gm.Players[1].Color}.\n")

    agent_behaviors = {
        0: lambda obs, info: rl_agent(obs, info, gm, model),
        1: lambda obs, info: human_agent(obs, info, gm),
        2: lambda obs, info: hoard_and_finish_agent(obs, info, gm)
    }

    while not done:
        current_idx = info["current_player_idx"]

        action = agent_behaviors[current_idx](obs, info)

        obs, _, done, _, info = env.step(action)

    print("\n🏆 Game finished! 🏆")

    for p in gm.Players:
        print(f"  {p.Color}: {p.Score} pts")


if __name__ == "__main__":
    train_loop()
    # game_loop()
