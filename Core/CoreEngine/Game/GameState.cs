using System;
using System.Collections.Generic;

namespace CoreEngine.Game
{
    /// !! Must be serializable to JSON
    /// Must use the exact same class in unity project
    [Serializable]
    public class GameState
    {
        public int TurnNumber { get; set; }
        public int CurrentPlayerIndex { get; set; }
        public bool IsGameOver { get; set; }
        public bool IsLastRound { get; set; }
        public string LastAction { get; set; } = string.Empty;

        public int TrainCardDeckCount { get; set; }
        public int TrainCardDiscardCount { get; set; }
        public int TicketDeckCount { get; set; }

        public List<int> FaceUpCards { get; set; } = new();

        public List<ClaimedRouteDto> ClaimedRoutes { get; set; } = new();
        public List<StationDto> BuiltStations { get; set; } = new();

        public List<PlayerStateDto> Players { get; set; } = new();
    }

    [Serializable]
    public class PlayerStateDto
    {
        public int PlayerIndex { get; set; }
        public string Name { get; set; } = string.Empty;
        public int Score { get; set; }
        public int RemainingTrains { get; set; }
        public int RemainingStations { get; set; }

        public List<int> TrainCardCounts { get; set; } = new();

        public List<TicketDto> Tickets { get; set; } = new();
    }

    [Serializable]
    public class ClaimedRouteDto
    {
        public int RouteId { get; set; }
        public string RouteKey { get; set; } = string.Empty;
        public int OwnerPlayerIndex { get; set; }
    }

    [Serializable]
    public class StationDto
    {
        public int CityId { get; set; }
        public string CityName { get; set; } = string.Empty;
        public int OwnerPlayerIndex { get; set; }
    }

    [Serializable]
    public class TicketDto
    {
        public int TicketId { get; set; }
        public int FromCityId { get; set; }
        public int ToCityId { get; set; }
        public string FromCityName { get; set; } = string.Empty;
        public string ToCityName { get; set; } = string.Empty;
        public int Points { get; set; }
        public bool IsCompleted { get; set; }
    }
}