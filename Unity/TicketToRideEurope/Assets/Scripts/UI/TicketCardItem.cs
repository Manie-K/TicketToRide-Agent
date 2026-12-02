using UnityEngine;

public class TicketCardItem : MonoBehaviour
{
    [Header("Miasta i punkty")]
    public GameObject city1;
    public GameObject city2;
    public int points;

    [Header("Komponent graficzny")]
    public SpriteRenderer spriteRenderer;

    // Metoda pomocnicza do ustawiania danych
    public void Setup(GameObject c1, GameObject c2, int pts, Sprite cardSprite)
    {
        city1 = c1;
        city2 = c2;
        points = pts;

        if (spriteRenderer != null && cardSprite != null)
        {
            spriteRenderer.sprite = cardSprite;
        }
    }
}
