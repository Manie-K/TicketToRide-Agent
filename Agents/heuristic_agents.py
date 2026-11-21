"""Small rule-based opponents for the Ticket to Ride Europe C# engine.

PlayerChoice is a C# record, so Python.NET exposes its payload as ``choice.value``
and its label as ``choice.Desc``. The payload is used for routes, draw choices,
and payments; descriptions are only a fallback / menu hint.
"""
from __future__ import annotations

_AGENT_CLOCKS = {}


def reset_agent_clock(gm):
    """Reset the approximate table-turn counter when a new game starts."""
    _AGENT_CLOCKS[id(gm)] = {"started": False, "last_player": None, "turns": 0}


def _desc(choice):
    return str(choice.Desc)


def _value(choice):
    # PlayerChoice record's positional member is lowercase `value`.
    return choice.value


def _turns(gm, descriptions):
    state = _AGENT_CLOCKS.setdefault(
        id(gm), {"started": False, "last_player": None, "turns": 0}
    )
    if descriptions and all(d.lower().startswith("keep tickets:") for d in descriptions):
        return 0
    player_index = int(gm.Players.IndexOf(gm.CurrentPlayer))
    if not state["started"]:
        state["started"] = True
        state["last_player"] = player_index
    elif player_index != state["last_player"]:
        state["turns"] += 1
        state["last_player"] = player_index
    return state["turns"]


def _tickets(player):
    return list(player.TicketsHand)


def _ticket_endpoints(ticket):
    return str(ticket.Origin.Name), str(ticket.Destination.Name)


def _route_ticket_bonus(route, player):
    """A deliberately simple signal: favor route endpoints on held tickets."""
    a, b = str(route.Origin.Name), str(route.Destination.Name)
    bonus = 0.0
    for ticket in _tickets(player):
        x, y = _ticket_endpoints(ticket)
        if (a == x and b == y) or (a == y and b == x):
            bonus += 100.0  # this route completes the ticket directly
        elif a in (x, y) or b in (x, y):
            bonus += 8.0    # starts from or reaches a ticket endpoint
    return bonus


def _route_score(route, player, style):
    length = int(route.Length)
    points = {1: 1, 2: 2, 3: 4, 4: 7, 6: 15, 8: 21}.get(length, length)
    score = points / max(1, length)
    if style != "pure_hoarder":
        score += _route_ticket_bonus(route, player)
    else:
        score += length * 0.5
    return score


def _best_route_index(choices, player, style):
    return max(
        range(int(choices.Count)),
        key=lambda i: _route_score(_value(choices[i]), player, style),
    )


def _payment_index(choices):
    """Preserve locomotives where possible; tunnel back-out is a last resort."""
    payable = []
    for i in range(int(choices.Count)):
        value = _value(choices[i])
        desc = _desc(choices[i]).lower()
        if value is not None and hasattr(value, "Locomotives"):
            payable.append((int(value.Locomotives), i))
        elif "pay extra" in desc:
            payable.append((0, i))
    if payable:
        return min(payable)[1]
    return 0


def _ticket_subset_index(choices, player):
    """Keep one additional, lower-point ticket rather than accumulating debt."""
    current_count = len(_tickets(player))
    ranked = []
    for i in range(int(choices.Count)):
        kept = list(_value(choices[i]))
        # At setup there is already one mandatory long ticket; keep one regular.
        extra_count = max(0, len(kept))
        points = sum(float(getattr(ticket, "Points", 10)) for ticket in kept)
        score = -100.0 * abs(extra_count - 1) - points
        if current_count >= 2:
            score -= 10000.0
        ranked.append((score, -i, i))
    return max(ranked)[2]


def _draw_card_index(choices, gm, player):
    counts = {}
    for card in player.TrainsHand:
        name = "locomotive" if card.IsLocomotive else str(card.Color).lower()
        counts[name] = counts.get(name, 0) + 1
    ranked = []
    for i in range(int(choices.Count)):
        draw = _value(choices[i])
        if not hasattr(draw, "IsDeck"):
            ranked.append((0.5, i))  # blind draw
            continue
        if bool(draw.IsDeck):
            ranked.append((0.5, i))
            continue
        card = gm.FaceUpCards[int(draw.SlotIndex)]
        if card is None:
            ranked.append((-100.0, i))
        elif card.IsLocomotive:
            # Taking a face-up locomotive uses both draws; avoid unless forced.
            ranked.append((-1.0, i))
        else:
            color = str(card.Color).lower()
            # Favor colors with fewer cards already in hand.
            ranked.append((1.0 - 0.15 * counts.get(color, 0), i))
    return max(ranked)[1]


def _city_index(choices, player):
    target_cities = set()
    for ticket in _tickets(player):
        target_cities.update(_ticket_endpoints(ticket))
    for i in range(int(choices.Count)):
        city = _value(choices[i])
        if hasattr(city, "Name") and str(city.Name) in target_cities:
            return i
    return 0


def choose_heuristic(obs, info, gm, style="hoard_finish"):
    """Choose among the engine's current legal choices."""
    choices = gm.CurrentChoices
    count = int(choices.Count)
    if count <= 1:
        return 0

    player = gm.CurrentPlayer
    descriptions = [_desc(choices[i]) for i in range(count)]
    elapsed = _turns(gm, descriptions)
    opponent_count = max(1, int(gm.Players.Count) - 1)
    table_round = elapsed / opponent_count
    values = [_value(choices[i]) for i in range(count)]

    # Nested ticket-draft menu. The mandatory long ticket is already in hand.
    if descriptions and all(d.lower().startswith("keep tickets:") for d in descriptions):
        return _ticket_subset_index(choices, player)

    # Route menu: choice.value is the actual Route object.
    if all(hasattr(v, "Origin") and hasattr(v, "Length") for v in values):
        return _best_route_index(choices, player, style)

    # Card payment / tunnel extra-payment menu: choice.value is SpendOption,
    # except the tunnel's null-valued Back out choice.
    if any(v is None or hasattr(v, "Locomotives") for v in values):
        if any(v is None for v in values) or all(hasattr(v, "Locomotives") for v in values):
            return _payment_index(choices)

    # Card draw menu: choice.value is DrawChoice(SlotIndex, IsDeck).
    if all(hasattr(v, "IsDeck") for v in values):
        return _draw_card_index(choices, gm, player)

    # Station city menu. Stations are normally avoided; if forced, use one near
    # a held ticket endpoint where possible.
    if descriptions and all(d.lower().startswith("build station in ") for d in descriptions):
        return _city_index(choices, player)

    # Top-level action menu. The engine has already filtered illegal actions.
    action_names = [str(getattr(v, "Name", descriptions[i])).lower()
                    for i, v in enumerate(values)]
    draw_i = next((i for i, name in enumerate(action_names) if "draw train cards" in name), None)
    claim_i = next((i for i, name in enumerate(action_names) if "claim route" in name), None)
    tickets_i = next((i for i, name in enumerate(action_names) if "draw destination tickets" in name), None)
    station_i = next((i for i, name in enumerate(action_names) if "build train station" in name), None)

    if style in ("hoard_finish", "pure_hoarder") and table_round < 20 and draw_i is not None:
        return draw_i

    if claim_i is not None:
        available_routes = list(gm.GetClaimableRoutes(player))
        best = max((_route_score(route, player, style) for route in available_routes), default=0.0)
        # Fast Builder starts early; Hoard-and-Finish builds after its card phase.
        if style == "fast_builder" and best > 1.0:
            return claim_i
        if style in ("hoard_finish", "pure_hoarder") and table_round >= 20:
            return claim_i
        if draw_i is None:
            return claim_i

    if tickets_i is not None and len(_tickets(player)) < 2 and table_round > 24:
        return tickets_i
    if draw_i is not None:
        return draw_i
    if claim_i is not None:
        return claim_i
    if station_i is not None:
        return station_i
    return 0


def hoard_and_finish_agent(obs, info, gm):
    return choose_heuristic(obs, info, gm, "hoard_finish")


def fast_builder_agent(obs, info, gm):
    return choose_heuristic(obs, info, gm, "fast_builder")


def pure_hoarder_agent(obs, info, gm):
    return choose_heuristic(obs, info, gm, "pure_hoarder")
