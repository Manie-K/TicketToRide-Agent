using UnityEngine;
using System.Collections.Generic;

public class HandShowcaseTester : MonoBehaviour
{
    [Header("Wrzuc tutaj wszystkie swoje kolory kart z folderu:")]
    public List<Sprite> allPossibleCards = new List<Sprite>();

    // Funkcja uruchomi si� automatycznie zaraz po klikni�ciu PLAY
    void Start()
    {
        if (PlayerHandUIController.instance == null)
        {
            Debug.LogError("Nie znaleziono PlayerHandUIController na scenie!");
            return;
        }

        // Uruchamiamy pokaz z op�nieniem czasowym, �eby wszystko �adnie zobaczy�
        //StartCoroutine(RunShowcaseRoutine());
    }

    System.Collections.IEnumerator RunShowcaseRoutine()
    {
        // Czekamy p� sekundy na start, a� Unity za�aduje scen�
        yield return new WaitForSeconds(0.5f);

        Debug.Log("--- FAZA 1: Wyk�adamy wszystkie mo�liwe karty po kolei ---");
        foreach (Sprite card in allPossibleCards)
        {
            if (card != null)
            {
                PlayerHandUIController.instance.AddCardToHand(card);
                // Czekamy 0.3 sekundy mi�dzy ka�d� kart�, �eby zobaczy� jak wachlarz ro�nie!
                yield return new WaitForSeconds(0.3f);
            }
        }

        // Czekamy 1.5 sekundy przerwy przed pokazem licznik�w
        yield return new WaitForSeconds(1.5f);

        Debug.Log("--- FAZA 2: Zwi�kszamy liczniki dla 3 pierwszych kart ---");
        for (int i = 0; i < 3; i++)
        {
            // Sprawdzamy na wszelki wypadek czy mamy tyle kart na li�cie
            if (allPossibleCards.Count > i && allPossibleCards[i] != null)
            {
                // Dorzucamy drug� tak� sam� kart� -> nasz s�ownik w PlayerHandUIController to wykryje!
                PlayerHandUIController.instance.AddCardToHand(allPossibleCards[i]);

                // Kr�tka przerwa mi�dzy klikni�ciami
                yield return new WaitForSeconds(0.5f);
            }
        }

        Debug.Log("Pokaz zako�czony sukcesem!");
    }
}
