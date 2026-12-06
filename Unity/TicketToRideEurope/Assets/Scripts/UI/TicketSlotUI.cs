using UnityEngine;
using UnityEngine.UI;
using TMPro;

public class TicketSlotUI : MonoBehaviour
{
    public Image cardImage;
    public GameObject selectionBorder;
    private bool isSelected = false;
    private TicketCardItem assignedTicket; // ZMIANA: Zapamiętujemy cały obiekt biletu

    public void Setup(TicketCardItem ticket)
    {
        assignedTicket = ticket;

        if (cardImage != null && ticket.spriteRenderer != null)
        {
            cardImage.sprite = ticket.spriteRenderer.sprite;
        }

        SetSelected(false);
    }

    // NOWA METODA: Zwraca zapamiętany bilet po kliknięciu Confirm
    public TicketCardItem GetAssignedTicket()
    {
        return assignedTicket;
    }

    public void OnSlotClicked()
    {
        isSelected = !isSelected;
        if (selectionBorder != null)
            selectionBorder.SetActive(isSelected);
    }

    public bool IsSelected()
    {
        return isSelected;
    }

    public void SetSelected(bool selected)
    {
        isSelected = selected;
        if (selectionBorder != null)
            selectionBorder.SetActive(isSelected);
    }
}