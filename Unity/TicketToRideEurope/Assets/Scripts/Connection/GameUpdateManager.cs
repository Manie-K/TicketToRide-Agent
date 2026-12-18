using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using CoreEngine;
using CoreEngine.Game;
using UnityEngine;
using UnityEngine.UI;
using TMPro;

public class GameUpdateManager : MonoBehaviour
{
    private const int port = 5000;
    private static readonly ConcurrentQueue<GameState> pendingStates = new();

    private readonly Dictionary<string, RouteClickDetector> routesByKey = new();
    private readonly Dictionary<string, StationClickDetector> stationsByCity = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TicketCardItem> ticketsByKey = new();
    [SerializeField] private CardSpriteMapping[] cardSprites;
    [SerializeField] private Image[] faceUpCardSlots;

    [Header("Liczniki talii (CardsPanel)")]
    [SerializeField] private TextMeshProUGUI trainDeckSizeText;
    [SerializeField] private TextMeshProUGUI ticketDeckSizeText;

    private readonly int[] displayedHandCounts = new int[Enum.GetValues(typeof(TrainColor)).Length];
    private int displayedHandPlayerIndex = -1;

    private void Awake()
    {
        foreach (RouteClickDetector route in FindObjectsByType<RouteClickDetector>(FindObjectsSortMode.None))
        {
            if (!string.IsNullOrEmpty(route.routeKey))
            {
                routesByKey[route.routeKey] = route;
            }
        }
        Debug.Log($"[GameUpdateManager] Załadowano {routesByKey.Count} tras.");

        foreach (StationClickDetector station in FindObjectsByType<StationClickDetector>(FindObjectsSortMode.None))
        {
            string rawName = station.gameObject.name.Trim();
            string cityName = rawName.StartsWith("Station_", StringComparison.OrdinalIgnoreCase)
                ? rawName.Substring("Station_".Length)
                : rawName;

            if (!string.IsNullOrEmpty(cityName))
                stationsByCity[cityName] = station;
        }

        foreach (TicketCardItem ticketItem in FindObjectsByType<TicketCardItem>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (ticketItem == null || ticketItem.city1 == null || ticketItem.city2 == null)
                continue;

            string city1Name = StripCityPrefix(ticketItem.city1.name);
            string city2Name = StripCityPrefix(ticketItem.city2.name);

            string key = BuildTicketKey(city1Name, city2Name);
            if (!string.IsNullOrEmpty(key))
            {
                ticketsByKey[key] = ticketItem;
            }
        }
        Debug.Log($"[GameUpdateManager] Załadowano {ticketsByKey.Count} biletów ze sceny.");
    }

    [Serializable]
    private class CardSpriteMapping
    {
        public TrainColor Color;
        public Sprite Sprite;
    }

    private void Start()
    {
        _ = Task.Run(Listen);
    }

    private void Update()
    {
        if (!pendingStates.TryDequeue(out GameState state)) return;

        while (pendingStates.TryDequeue(out GameState latestState))
        {
            state = latestState;
        }

        ApplyPlayerState(state);
    }

    public static async Task Listen()
    {
        using UdpClient listener = new UdpClient(port);

        while (true)
        {
            UdpReceiveResult result = await listener.ReceiveAsync();
            string json = Encoding.UTF8.GetString(result.Buffer);

            try
            {
                GameState state = JsonUtility.FromJson<GameState>(json);

                if (state != null)
                {
                    OnGameStateReceived(state);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Invalid packet: {ex.Message}");
            }
        }
    }


    private static void OnGameStateReceived(GameState state)
    {
        if (state != null)
        {
            pendingStates.Enqueue(state);
        }
    }

    private void ApplyPlayerState(GameState state)
    {
        if (state.Players == null) return;

        List<PlayerStateDto> players = state.Players
            .OrderBy(player => player.PlayerIndex)
            .ToList();

        if (TurnUIController.instance != null)
        {
            List<string> playerNames = players
                .Select(player => player.Name ?? string.Empty)
                .ToList();

            TurnUIController.instance.InitializePlayerList(players.Count, playerNames);

            foreach (PlayerStateDto player in players)
            {
                int playerNumber = player.PlayerIndex + 1;
                TurnUIController.instance.UpdatePlayerCarriagesUI(playerNumber, player.RemainingTrains);
                TurnUIController.instance.UpdatePlayerPointsUI(playerNumber, player.Score);
            }
        }

        PlayerStateDto currentPlayer = players.FirstOrDefault(
            player => player.PlayerIndex == state.CurrentPlayerIndex);

        int currentPlayerNumber = currentPlayer != null
            ? currentPlayer.PlayerIndex + 1
            : TurnUIController.currentActivePlayer;

        if (currentPlayer != null)
        {
            TurnUIController.currentActivePlayer = currentPlayerNumber;

            if (TurnUIController.instance != null)
            {
                TurnUIController.instance.SetActivePlayerTurn(currentPlayerNumber, currentPlayer.Name);
            }

            if (LocalPlayerUIController.instance != null)
            {
                LocalPlayerUIController.instance.UpdateLocalPlayerStats(
                    currentPlayer.Name,
                    currentPlayer.RemainingTrains,
                    currentPlayer.RemainingStations);
            }

            ApplyCurrentPlayerHand(currentPlayer);
            ApplyPlayerTickets(currentPlayer);

        }

        ApplyClaimedRoutes(state, currentPlayerNumber);
        ApplyBuiltStations(state, currentPlayerNumber);
        ApplyFaceUpCards(state);
        ApplyDeckCounts(state);
    }

    private void ApplyCurrentPlayerHand(PlayerStateDto player)
    {
        PlayerHandUIController handUI = PlayerHandUIController.instance;
        if (handUI == null || player.TrainCardCounts == null) return;

        if (displayedHandPlayerIndex != player.PlayerIndex)
        {
            ClearDisplayedHand(handUI);
            displayedHandPlayerIndex = player.PlayerIndex;
        }

        for (int i = 0; i < displayedHandCounts.Length; i++)
        {
            Sprite cardSprite = GetCardSprite((TrainColor)i, handUI);
            if (cardSprite == null) continue;

            int targetCount = i < player.TrainCardCounts.Count
                ? Mathf.Max(0, player.TrainCardCounts[i])
                : 0;

            while (displayedHandCounts[i] < targetCount)
            {
                handUI.AddCardToHand(cardSprite);
                displayedHandCounts[i]++;
            }

            while (displayedHandCounts[i] > targetCount)
            {
                handUI.SpendCard(cardSprite);
                displayedHandCounts[i]--;
            }
        }
    }

    private void ClearDisplayedHand(PlayerHandUIController handUI)
    {
        for (int i = 0; i < displayedHandCounts.Length; i++)
        {
            Sprite cardSprite = GetCardSprite((TrainColor)i, handUI);
            if (cardSprite != null)
            {
                for (int count = 0; count < displayedHandCounts[i]; count++)
                {
                    handUI.SpendCard(cardSprite);
                }
            }

            displayedHandCounts[i] = 0;
        }
    }

    private Sprite GetCardSprite(TrainColor color, PlayerHandUIController handUI)
    {
        if (color == TrainColor.Locomotive && handUI.locomotiveSprite != null)
        {
            return handUI.locomotiveSprite;
        }

        if (cardSprites == null) return null;

        foreach (CardSpriteMapping mapping in cardSprites)
        {
            if (mapping != null && mapping.Color == color)
            {
                return mapping.Sprite;
            }
        }

        return null;
    }

    private void ApplyClaimedRoutes(GameState state, int activePlayerNumber)
    {
        if (state.ClaimedRoutes == null || routesByKey == null) return;

        int previousPlayerNumber = TurnUIController.currentActivePlayer;
        try
        {
            foreach (ClaimedRouteDto route in state.ClaimedRoutes)
            {
                if (route == null || string.IsNullOrEmpty(route.RouteKey))
                    continue;

                if (!routesByKey.TryGetValue(route.RouteKey, out RouteClickDetector routeVisual) || routeVisual == null)
                {
                    Debug.LogWarning($"[GameUpdateManager] Nie znaleziono trasy o kluczu: {route.RouteKey}");
                    continue;
                }

                if (routeVisual.playerWagonSprites == null
                    || route.OwnerPlayerIndex < 0
                    || route.OwnerPlayerIndex >= routeVisual.playerWagonSprites.Length
                    || routeVisual.playerWagonSprites[route.OwnerPlayerIndex] == null)
                {
                    Debug.LogWarning($"[GameUpdateManager] Brak sprite'a wagonika dla gracza {route.OwnerPlayerIndex} na trasie {route.RouteKey}");
                    continue;
                }

                TurnUIController.currentActivePlayer = route.OwnerPlayerIndex + 1;
                routeVisual.BuildRouteVisuals();
            }
        }
        finally
        {
            TurnUIController.currentActivePlayer = activePlayerNumber > 0
                ? activePlayerNumber
                : previousPlayerNumber;
        }
    }

    private void ApplyBuiltStations(GameState state, int activePlayerNumber)
    {
        if (state.BuiltStations == null || stationsByCity.Count == 0) return;

        int previousPlayerNumber = TurnUIController.currentActivePlayer;
        try
        {
            foreach (StationDto station in state.BuiltStations)
            {
                if (station == null || string.IsNullOrEmpty(station.CityName)) continue;

                if (!stationsByCity.TryGetValue(station.CityName, out StationClickDetector stationVisual) || stationVisual == null)
                {
                    Debug.LogWarning($"[GameUpdateManager] Nie znaleziono miasta dla dworca: {station.CityName}");
                    continue;
                }

                if (station.OwnerPlayerIndex < 0 || station.OwnerPlayerIndex >= state.Players.Count)
                    continue;

                TurnUIController.currentActivePlayer = station.OwnerPlayerIndex + 1;
                stationVisual.BuildStationVisuals();
            }
        }
        finally
        {
            TurnUIController.currentActivePlayer = activePlayerNumber > 0
                ? activePlayerNumber
                : previousPlayerNumber;
        }
    }

    private void ApplyFaceUpCards(GameState state)
    {
        if (state.FaceUpCards == null || faceUpCardSlots == null) return;

        PlayerHandUIController handUI = PlayerHandUIController.instance;

        for (int i = 0; i < faceUpCardSlots.Length; i++)
        {
            Image slotImage = faceUpCardSlots[i];
            if (slotImage == null) continue;

            int colorIndex = i < state.FaceUpCards.Count ? state.FaceUpCards[i] : -1;
            Sprite cardSprite = colorIndex >= 0
                ? GetCardSprite((TrainColor)colorIndex, handUI)
                : null;

            slotImage.sprite = cardSprite;
            slotImage.enabled = cardSprite != null;
        }
    }

    private void ApplyPlayerTickets(PlayerStateDto player)
    {
        if (TurnUIController.instance == null) return;

        var playerTickets = new List<TicketCardItem>();
        if (player.Tickets != null)
        {
            foreach (TicketDto ticket in player.Tickets)
            {
                if (ticket == null) continue;

                string key = BuildTicketKey(ticket.FromCityName, ticket.ToCityName);
                if (ticketsByKey.TryGetValue(key, out TicketCardItem item) && item != null)
                {
                    playerTickets.Add(item);
                }
                else
                {
                    Debug.LogWarning($"[GameUpdateManager] Nie znaleziono obiektu biletu dla: {ticket.FromCityName} - {ticket.ToCityName}");
                }
            }
        }

        TurnUIController.instance.SyncPlayerTicketsUI(player.PlayerIndex + 1, playerTickets);
    }

    private static string StripCityPrefix(string rawName)
    {
        string clean = rawName.Trim();
        if (clean.StartsWith("City_", StringComparison.OrdinalIgnoreCase))
            clean = clean.Substring("City_".Length);
        return clean;
    }

    private static string BuildTicketKey(string cityA, string cityB)
    {
        string a = NormalizeCityName(cityA);
        string b = NormalizeCityName(cityB);
        return string.CompareOrdinal(a, b) < 0 ? $"{a}_{b}" : $"{b}_{a}";
    }

    private static string NormalizeCityName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;

        string decomposed = name.Trim().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (char c in decomposed)
        {
            var category = System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c);
            if (category == System.Globalization.UnicodeCategory.NonSpacingMark) continue;

            char lower = char.ToLowerInvariant(c);
            if (lower == 'ø') sb.Append('o');
            else if (lower == 'ł') sb.Append('l');
            else if (char.IsLetterOrDigit(lower)) sb.Append(lower);
        }
        return sb.ToString();
    }

    private void ApplyDeckCounts(GameState state)
    {
        if (trainDeckSizeText != null)
        {
            trainDeckSizeText.text = state.TrainCardDeckCount.ToString();
        }

        if (ticketDeckSizeText != null)
        {
            ticketDeckSizeText.text = state.TicketDeckCount.ToString();
        }
    }

}