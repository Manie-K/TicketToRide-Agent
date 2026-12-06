using UnityEngine;
using UnityEngine.UI;
using System.Collections.Generic;
using TMPro;

public class PlayerTicketViewer : MonoBehaviour
{
    public Image topTicketImage;
    private List<TicketCardItem> myTickets = new List<TicketCardItem>();
    private int currentIndex = 0;

    public void AddTicketToPlayerStack(TicketCardItem newTicket)
    {
        if (newTicket == null) return;

        myTickets.Add(newTicket);
        currentIndex = myTickets.Count - 1;
        UpdateDisplayedTicket();
    }

    public void OnTicketStackClicked()
    {
        if (myTickets.Count == 0) return;

        currentIndex = (currentIndex + 1) % myTickets.Count;
        UpdateDisplayedTicket();
    }

    private void UpdateDisplayedTicket()
    {
        if (topTicketImage != null && myTickets.Count > 0)
        {
            // ZMIANA w linijce 32: Pobieramy grafikę ze SpriteRenderera danego biletu
            TicketCardItem currentTicket = myTickets[currentIndex];
            if (currentTicket.spriteRenderer != null)
            {
                topTicketImage.sprite = currentTicket.spriteRenderer.sprite;
                topTicketImage.gameObject.SetActive(true);
            }
        }
    }
}