using System;
using System.Collections.Generic;

namespace CoreEngine.Game
{
    /// !! Must be serializable to JSON
    /// Must use the exact same class in unity project
    [Serializable]
    public class GameState
    {
        public int TurnNumber;
        public int CurrentPlayerIndex;
        public bool IsGameOver;
        public bool IsLastRound ;
        public string LastAction = string.Empty;

        public int TrainCardDeckCount ;
        public int TrainCardDiscardCount ;
        public int TicketDeckCount ;

        public List<int> FaceUpCards = new();

        public List<ClaimedRouteDto> ClaimedRoutes = new();
        public List<StationDto> BuiltStations = new();

        public List<PlayerStateDto> Players = new();
    }

    [Serializable]
    public class PlayerStateDto
    {
        public int PlayerIndex ;
        public string Name = string.Empty;
        public int Score ;
        public int RemainingTrains ;
        public int RemainingStations ;

        public List<int> TrainCardCounts = new();

        public List<TicketDto> Tickets = new();
    }

    [Serializable]
    public class ClaimedRouteDto
    {
        public int RouteId ;
        public string RouteKey = string.Empty;
        public int OwnerPlayerIndex ;
    }

    [Serializable]
    public class StationDto
    {
        public int CityId ;
        public string CityName = string.Empty;
        public int OwnerPlayerIndex ;
    }

    [Serializable]
    public class TicketDto
    {
        public int TicketId ;
        public int FromCityId ;
        public int ToCityId ;
        public string FromCityName = string.Empty;
        public string ToCityName = string.Empty;
        public int Points ;
        public bool IsCompleted ;
    }
}