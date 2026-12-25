# AirPlay2Win

Récepteur **AirPlay 2 audio** natif pour Windows 10/11. Le PC apparaît comme une enceinte dans le menu AirPlay
de l'iPhone, **seul ou groupé avec un HomePod**, et joue en synchronisation avec les autres enceintes du groupe.

- 100 % natif Windows : C# / .NET 8, sans WSL, Cygwin ni Docker
- Synchronisation multi-pièces par l'horloge PTP du groupe AirPlay 2
- Application discrète dans la zone de notification
- Exécutable autonome : rien à installer, pas même .NET

> Projet indépendant, sans lien avec Apple. AirPlay, HomePod et iPhone sont des marques d'Apple Inc.

## Installation

1. Télécharger `AirPlay2Win-<version>-win-x64.zip` depuis la page **Releases** et le décompresser.
2. Lancer `AirPlay2Win.exe` : une icône de haut-parleur apparaît près de l'horloge.
3. Clic sur l'icône → **Paramètres** → **Pare-feu…** pour ouvrir les ports (droits administrateur demandés une fois).

Sur l'iPhone : Centre de contrôle → icône AirPlay de la carte audio → cocher le PC (et le HomePod si besoin).

### Paramètres

| Réglage | Effet |
|---|---|
| Nom de l'enceinte | Nom affiché sur l'iPhone |
| Sortie audio | Périphérique Windows utilisé (défaut, casque, HDMI…) |
| Volume local | Volume propre au PC, en plus de celui de l'iPhone |
| Ignorer le volume de l'iPhone | Toujours plein volume sur le PC |
| Calage automatique | Mesure et compense le retard d'une sortie virtuelle (SpatialHub, Sonar, VB-Cable) en comparant le son envoyé à celui qui arrive à l'écran ou au casque. Sans micro. |
| Décalage de latence | Compense ce que Windows ne mesure pas (HDMI, ampli, Bluetooth). Plus haut si le PC est en retard sur le HomePod. |
| Interface réseau | Automatique par défaut (les cartes virtuelles VirtualBox/Hyper-V sont écartées) |
| Démarrer avec Windows | Lancement à l'ouverture de session (registre utilisateur, sans droits admin) |

Réglages, identité et journaux : `%LOCALAPPDATA%\AirPlay2Win`.

### Ports

TCP 7000 (commandes), UDP 319/320 (horloge PTP), TCP/UDP 7001–7010 (audio). Le script
[`scripts/firewall.ps1`](scripts/firewall.ps1) crée les règles (`-IncludePublic` si le Wi-Fi est en profil Public,
`-Remove` pour les supprimer).

## Fonctionnement

Le détail du protocole, des choix techniques et des risques est dans [docs/PROTOCOLE.md](docs/PROTOCOLE.md).

```
mDNS (DnsServiceRegister) → GET /info → pair-setup transient (SRP-6a 3072, SHA-512)
→ canal RTSP chiffré (ChaCha20-Poly1305) → fp-setup → SETUP (PTP) → SETUP (flux audio)
→ paquets audio chiffrés → décodage ALAC/AAC (Media Foundation) → WASAPI, à l'heure PTP du groupe
```

| Dossier | Contenu |
|---|---|
| `src/AirPlay2Win.Core` | Protocole : mDNS, RTSP, appairage, crypto, PTP, audio |
| `src/AirPlay2Win.App` | Application WPF de la zone de notification |
| `src/AirPlay2Win.Host` | Hôte console (débogage) : `dotnet run --project src/AirPlay2Win.Host -- --name "Test"` |
| `tests/AirPlay2Win.Tests` | Tests xUnit (vecteurs RFC 5054, 8439, 8032, implémentation Python indépendante, ffmpeg) |

## Construire depuis les sources

Prérequis : SDK .NET 8.

```powershell
dotnet test
powershell -ExecutionPolicy Bypass -File scripts\publish.ps1   # → publish\AirPlay2Win-<version>-win-x64.zip
```

Une étiquette `v*` poussée sur GitHub construit et publie automatiquement la release (`.github/workflows/build.yml`).

## Limites connues

- Audio uniquement (pas de vidéo ni de recopie d'écran).
- Pas d'ajout à l'app Maison (appairage HomeKit complet non implémenté).
- Les paquets perdus non retransmis donnent un court silence.

## Licence

MIT, voir [LICENSE](LICENSE). Parties adaptées de Shairport Sync et autres notices :
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
