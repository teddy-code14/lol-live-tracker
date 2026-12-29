# Scrubby Live Tracker (Open Source)

Mini utilitaire Windows ultra-léger (~30 Ko) qui enrichit automatiquement tes condensés vidéo **Scrubby** (SoloQ, Flex, Scrims et Parties Personnalisées).

## Pourquoi ce tracker est 100 % sûr pour les streamers

Tout tient dans **un seul fichier source lisible** : [`Program.cs`](Program.cs).

- **Zéro hook clavier / souris** : aucun keylogger.
- **Zéro capture** : pas de screenshot, pas de capture vidéo, pas d'enregistrement micro/Discord.
- **Zéro lecture mémoire / injection** : aucune interaction avec les processus League of Legends ou Vanguard.
- **Zéro droit administrateur** : fonctionne en simple utilisateur Windows.
- **Consommation quasi nulle** : ~0,0 % CPU et quelques Mo de RAM (0 FPS perdu).
- **Zéro dépendance** : compile nativement avec Windows (.NET Framework 4.8).

## Les 2 seules connexions réseau dans tout le programme

1. **Lecture locale Riot officielle (`https://127.0.0.1:2999/liveclientdata/allgamedata`)** : API officielle de Riot Games sur ton propre PC pendant une partie.
2. **Envoi optionnel en fin de partie (`POST <server_url>/api/tracker/ingest`)** : envoie uniquement le résumé JSON du match terminé à ton compte **Scrubby** (`https://scrubby.fr`) à l'aide de ton token personnel (`X-Tracker-Token`).

Une copie du JSON envoyé est toujours enregistrée localement dans `matches/` : tu peux l'ouvrir avec Bloc-notes à tout moment pour vérifier exactement ce qu'il contient.

## Données enregistrées dans le JSON

- Pseudo en jeu, champion joué, runes équipées, mode de jeu, heures de début/fin
- Événements officiels Riot (kills, assists, objectifs, tours, victoire/défaite)
- Moments de trades (`Trade_HP_Loss` via chute de PV) et survies clutch (`Low_HP_Clutch`)
- Horodatage des sorts (`Spell_Cast` via variation de mana/énergie)
- Achats d'objets (`Item_Purchased` avec filtre anti-annulation)
- Pauses détectées (utile en tournoi / scrim)

## 1er lancement Windows (SmartScreen)

Comme c'est un petit outil open source sans certificat de signature payant, Windows peut afficher l'écran *« Windows a protégé votre ordinateur »* lors du premier lancement : clique sur **Informations complémentaires** → **Exécuter quand même** (une seule fois), ou compile-le toi-même en 1 clic via `build.bat`.

## Désinstallation propre en 1 clic

Clic droit sur l'icône **Scrubby** dans la barre des tâches → **Désinstaller proprement...** : cela retire automatiquement l'entrée de démarrage Windows et supprime uniquement les fichiers du tracker (`LoLLiveTracker.exe`, `config.json`, `LISEZMOI.txt`, `matches/`).

## Compiler soi-même en 1 clic

Sur n'importe quel PC Windows 10/11 (rien à installer) :

```bat
build.bat
```

Cela produit `dist\LoLLiveTracker.exe` ainsi que son empreinte `SHA-256`.
Pour lancer les tests unitaires intégrés :

```bat
dist\LoLLiveTracker.exe --selftest
```
