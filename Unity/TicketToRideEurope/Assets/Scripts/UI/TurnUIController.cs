using UnityEngine;
using TMPro;
using System.Collections.Generic; 

public class TurnUIController : MonoBehaviour
{
    public static TurnUIController instance;

    [Header("Górny Baner Tury:")]
    public TextMeshProUGUI turnBannerText;

    [Header("Lista Kafelków Graczy (Wszystkie 5 okienek):")]
    public PlayerUIItem[] allPlayersUI;

    [Header("Stosy biletów dla ka¿dego gracza (indeks 0 = Gracz 1 itd.)")]
    public PlayerTicketViewer[] playerTicketViewers;

    [Header("Kontroler losowania biletów")]
    public DrawTicketsController drawTicketsController;

    [Header("Panel szczegó³ów aktywnego gracza (LocalPlayerDetailPanel):")]
    public TextMeshProUGUI detailPlayerNameText;
    public TextMeshProUGUI detailCarriagesText;
    public TextMeshProUGUI detailStationsText;
    public TextMeshProUGUI detailPointsText;

    public static int currentActivePlayer = 1;

    void Awake()
    {
        if (instance == null) instance = this;
        else Destroy(gameObject);
    }

    public void InitializePlayerList(int totalPlayersInGame, List<string> playerNames)
    {
        for (int i = 0; i < allPlayersUI.Length; i++)
        {
            if (allPlayersUI[i] != null)
            {
                bool shouldBeVisible = (i < totalPlayersInGame);
                allPlayersUI[i].gameObject.SetActive(shouldBeVisible);

                if (shouldBeVisible && playerNames != null && i < playerNames.Count)
                {
                    allPlayersUI[i].SetPlayerName(playerNames[i]);
                }
            }
        }
    }

    public void SetActivePlayerTurn(int playerNumber, string playerCustomName)
    {
        currentActivePlayer = playerNumber;

        if (turnBannerText != null)
        {
            turnBannerText.text = "Player's turn: " + playerCustomName;
        }

        for (int i = 0; i < allPlayersUI.Length; i++)
        {
            if (allPlayersUI[i] != null && allPlayersUI[i].gameObject.activeSelf)
            {
                bool isThisPlayerActive = (i == playerNumber - 1);
                allPlayersUI[i].SetActiveStatus(isThisPlayerActive);

                if (isThisPlayerActive)
                {
                    allPlayersUI[i].SetPlayerName(playerCustomName);
                }
            }
        }

        int activeIndex = playerNumber - 1;
        if (drawTicketsController != null && playerTicketViewers != null &&
            activeIndex >= 0 && activeIndex < playerTicketViewers.Length)
        {
            drawTicketsController.playerTicketViewer = playerTicketViewers[activeIndex];
        }

        if (playerTicketViewers != null)
        {
            for (int i = 0; i < playerTicketViewers.Length; i++)
            {
                if (playerTicketViewers[i] != null && playerTicketViewers[i] != playerTicketViewers[activeIndex])
                {
                    playerTicketViewers[i].gameObject.SetActive(false);
                }
            }

            if (activeIndex >= 0 && activeIndex < playerTicketViewers.Length && playerTicketViewers[activeIndex] != null)
            {
                playerTicketViewers[activeIndex].gameObject.SetActive(true);
            }
        }

        if (detailPlayerNameText != null)
        {
            detailPlayerNameText.text = playerCustomName;
        }

        if (CoreEngine.Game.GameManager.Instance != null && CoreEngine.Game.GameManager.Instance.CurrentPlayer != null)
        {
            var p = CoreEngine.Game.GameManager.Instance.CurrentPlayer;
            if (detailCarriagesText != null) detailCarriagesText.text = $"Carriages: {p.TrainsRemaining}";
            if (detailPointsText != null) detailPointsText.text = $"Points: {p.Score}";
        }
    }

    public void UpdatePlayerCarriagesUI(int playerNumber, int currentCarriages)
    {
        int index = playerNumber - 1;
        if (index >= 0 && index < allPlayersUI.Length && allPlayersUI[index] != null)
        {
            allPlayersUI[index].SetPlayerCarriages(currentCarriages);
        }
    }

    public void UpdatePlayerPointsUI(int playerNumber, int currentPoints)
    {
        int index = playerNumber - 1;
        if (index >= 0 && index < allPlayersUI.Length && allPlayersUI[index] != null)
        {
            allPlayersUI[index].SetPlayerPoints(currentPoints);
        }
    }
    public void UpdatePlayerTicketsUI(int playerNumber, TicketCardItem newTicket)
    {
        int index = playerNumber - 1;
        if (playerTicketViewers != null && index >= 0 && index < playerTicketViewers.Length &&
            playerTicketViewers[index] != null && newTicket != null)
        {
            playerTicketViewers[index].AddTicketToPlayerStack(newTicket);
        }
    }

    public void SyncPlayerTicketsUI(int playerNumber, List<TicketCardItem> tickets)
    {
        int index = playerNumber - 1;
        if (playerTicketViewers != null && index >= 0 && index < playerTicketViewers.Length &&
            playerTicketViewers[index] != null)
        {
            playerTicketViewers[index].SyncTickets(tickets);
        }
    }
}
