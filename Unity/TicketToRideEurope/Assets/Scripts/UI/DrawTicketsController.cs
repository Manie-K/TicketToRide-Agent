using UnityEngine;
using UnityEngine.UI;
using System.Collections.Generic;

public class DrawTicketsController : MonoBehaviour
{
    [Header("Główny Panel Popup")]
    public GameObject popupPanel;

    [Header("Wszystkie dostępne obiekty biletów ze sceny")]
    public List<TicketCardItem> allTickets;

    [Header("Trzy sloty kart na ekranie")]
    public TicketSlotUI[] ticketSlots; 

    [Header("Przycisk Zatwierdź")]
    public Button confirmButton;

    [Header("Referencja do stosu biletów gracza (np. skrypt zarządzający stosem)")]
    public PlayerTicketViewer playerTicketViewer;

    // Uwaga! Ta funkcja sama odpowiada za losowanie biletów ze stosu - w razie potrzeby należy zmienić.
    public void OpenDrawTicketsPopup()
    {
        if (popupPanel != null)
            popupPanel.SetActive(true);

        if (allTickets == null || allTickets.Count < 3)
        {
            Debug.LogWarning("[BILETY] Za mało biletów na liście w Inspektorze!");
            return;
        }

        List<TicketCardItem> pool = new List<TicketCardItem>(allTickets);
        for (int i = 0; i < ticketSlots.Length; i++)
        {
            if (pool.Count == 0) break;

            int randomIndex = Random.Range(0, pool.Count);
            TicketCardItem chosenTicket = pool[randomIndex];
            pool.RemoveAt(randomIndex);

            ticketSlots[i].gameObject.SetActive(true);
            ticketSlots[i].Setup(chosenTicket); 
        }
    }

    public void OnConfirmClicked()
    {
        int selectedCount = 0;
        List<TicketCardItem> chosenTickets = new List<TicketCardItem>();

        foreach (var slot in ticketSlots)
        {
            if (slot.gameObject.activeSelf && slot.IsSelected())
            {
                selectedCount++;
                TicketCardItem ticket = slot.GetAssignedTicket();
                if (ticket != null)
                {
                    chosenTickets.Add(ticket);
                }
            }
        }

        if (selectedCount < 1)
        {
            Debug.LogWarning("[BILETY] Musisz wybrać co najmniej jeden bilet przed zatwierdzeniem!");
            return;
        }

        if (playerTicketViewer != null)
        {
            foreach (var ticket in chosenTickets)
            {
                playerTicketViewer.AddTicketToPlayerStack(ticket);
            }
        }

        Debug.Log($"[BILETY] Zatwierdzono i dodano {selectedCount} biletów do stosu gracza.");

        if (popupPanel != null)
            popupPanel.SetActive(false);
    }
}