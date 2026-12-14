using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.UI;

public class PlayerTicketViewer : MonoBehaviour
{
    public Image topTicketImage;
    private List<TicketCardItem> myTickets = new List<TicketCardItem>();
    private int currentIndex = 0;

    public void SyncTickets(List<TicketCardItem> newTickets)
    {
        if (newTickets == null || newTickets.Count == 0)
        {
            myTickets.Clear();
            currentIndex = 0;
            if (topTicketImage != null)
            {
                topTicketImage.gameObject.SetActive(false);
            }
            return;
        }

        if (myTickets.SequenceEqual(newTickets))
        {
            if (topTicketImage != null && !topTicketImage.gameObject.activeSelf)
            {
                UpdateDisplayedTicket();
            }
            return;
        }

        bool addedNew = newTickets.Count > myTickets.Count;
        myTickets = new List<TicketCardItem>(newTickets);
        currentIndex = addedNew
            ? myTickets.Count - 1
            : Mathf.Clamp(currentIndex, 0, myTickets.Count - 1);

        UpdateDisplayedTicket();
    }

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
            TicketCardItem currentTicket = myTickets[currentIndex];
            if (currentTicket != null && currentTicket.spriteRenderer != null)
            {
                topTicketImage.sprite = currentTicket.spriteRenderer.sprite;
                topTicketImage.gameObject.SetActive(true);
            }
        }
    }
}