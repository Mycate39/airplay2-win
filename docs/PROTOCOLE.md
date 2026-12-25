# Protocole AirPlay 2 (récepteur audio) — synthèse de la phase 0

> Rédigé à partir de la lecture du code de `mikebrady/shairport-sync` (commit du 10/11/2026), `mikebrady/nqptp` (14/10/2026) et `openairplay/airplay2-receiver` (03/10/2023).
> Les références `fichier:ligne` renvoient à ces dépôts. Ce document décrit le protocole tel que ces projets l'ont rétro-ingéniéré : ce n'est pas une spécification Apple.

---

## 0. Licences des références

| Projet | Licence | Ce qu'on a le droit d'en faire |
|---|---|---|
| **shairport-sync** | MIT (fichier `LICENSES` + en-têtes). `pair_ap/` : MIT (Espen Jürgensen), `pair_ap/evrtsp` : BSD-3 | On peut s'inspirer du code et le porter en citant le copyright dans `THIRD-PARTY-NOTICES.md`. |
| **nqptp** | **GPL v2** | Porter le code obligerait notre projet à passer en GPL. On s'en sert **uniquement comme référence de comportement** et on réimplémente l'algorithme de zéro (IEEE 1588 / 802.1AS + description ci-dessous). |
| **airplay2-receiver** (Python) | **Aucune licence** (ni fichier, ni mention dans le README), donc tous droits réservés | Lecture seule, pour comprendre le protocole. On ne copie rien. |
| Apple ALAC (`apple_alac.cpp` en est un wrapper) | Apache 2.0 (décodeur Apple d'origine) | Portage possible en C# avec la notice. |

**Licence proposée pour notre projet : MIT**, compatible avec shairport-sync.

---

## 1. Vue d'ensemble d'une session

```
iPhone                                   PC (notre récepteur)
  │  mDNS  _airplay._tcp / _raop._tcp  ◄──  annonce (TXT: features, flags, deviceid, pk, pi, gid…)
  │── TCP 7000 ─────────────────────────►  GET /info              (plist binaire)
  │                                        POST /pair-setup ×2    (SRP-6a transient, PIN 3939)
  │       ═══ à partir d'ici, tout le canal RTSP est chiffré ChaCha20-Poly1305 ═══
  │                                        (POST /fp-setup ×2 éventuellement, réponses figées)
  │                                        SETUP #1  timingProtocol=PTP, timingPeerInfo, groupUUID
  │                                            → eventPort, timingPeerInfo (nos adresses)
  │◄── TCP eventPort (connexion inverse, chiffrée « Events ») ──
  │                                        SETPEERS  (liste des IP des horloges PTP du groupe)
  │── UDP 319/320 (PTP Sync/Follow_Up/Announce) ──► horloge
  │                                        SETUP #2  streams[{type 103|96, shk, ct, audioFormat, spf…}]
  │                                            → dataPort, controlPort, audioBufferSize
  │                                        RECORD
  │                                        SETRATEANCHORTIME (networkTimeSecs/Frac, rtpTime, rate)
  │── TCP dataPort (103 buffered/AAC)  ou  UDP dataPort (96 realtime/ALAC) ──► audio chiffré
  │                                        SET_PARAMETER volume, FLUSHBUFFERED, SETRATEANCHORTIME…
  │                                        TEARDOWN
```

---

## 2. Annonce mDNS

Deux services sur **le même port (7000)** (`bonjour_strings.c:63-217`).

### 2.1 `_airplay._tcp` — nom d'instance = nom de l'enceinte
| Clé | Valeur (shairport-sync) | Rôle |
|---|---|---|
| `acl` | `0` | Contrôle d'accès |
| `deviceid` | `AA:BB:CC:DD:EE:FF` | Identifiant stable (MAC réelle ou générée puis mémorisée) |
| `features` | `0x401C4A00,0x1C340` | 64 bits, **32 bits bas d'abord** |
| `fex` | base64 des 8 octets de `features` en little-endian, sans `=` | |
| `flags` | `0x4` | statusFlags : bit 2 = « câble audio branché » |
| `gid` | UUID du groupe (au repos = `pi`) | Mis à jour après le SETUP (il faut ré-annoncer) |
| `igl` / `gcgl` | `0` / `0` ou `1` | Est leader / le groupe contient le leader |
| `model` | `ShairportSync` (chez nous : `AirPlay2Win`) | |
| `protovers` | `1.1` | |
| `pi` | UUID dérivé de deviceid | Public identifier |
| `psi` | UUID aléatoire persistant | Pairing identity |
| `pk` | Clé publique **Ed25519** en hexa (32 octets) | Identité long terme du récepteur |
| `srcvers` | `366.0` | Version AirPlay annoncée |
| `fv` | version du firmware | |

**Features** (`shairport.c:1999-2053`) : `0x00010340401C4A00 | bit46 | bit47 = 0x0001C340401C4A00`.
Bits utiles : 9 (audio), 11 (audio redundant), 14/15/16/17 (métadonnées AP1), 18 (format audio étendu), 30 (unifié), 38 (CoreUtils pairing), 40 (buffered audio), 41 (**PTP clock**), 46 (HomeKit pairing), 47 (?), 48 (**transient pairing**), 50 (métadonnées en plist via `/command`, optionnel).
On démarre **avec exactement la valeur de shairport-sync**, qui est connue pour être groupable avec un HomePod. On ne la change ensuite qu'un bit à la fois.

### 2.2 `_raop._tcp` — nom d'instance = `<deviceid sans ':'>@<nom>`
`cn=0,1  da=true  et=0,1  ft=<features>  fv=…  sf=0x4  md=0,1,2  am=<model>  pk=…  tp=UDP  vn=65537  vs=366.0`

### 2.3 Sous Windows
* `DnsServiceRegister` (dnsapi.dll, **Windows 10 1809+**) : on passe un `DNS_SERVICE_INSTANCE` avec les tableaux de clés/valeurs TXT. Le service mDNS de Windows (svchost, `0.0.0.0:5353`) gère les sondes et les réponses.
* Pour **modifier les TXT** (changement de `gid` après SETUP), il faut `DnsServiceDeRegister` puis `DnsServiceRegister`. Pas d'API de mise à jour.
* Le **service Bonjour d'Apple tourne déjà sur ce PC** (`mDNSResponder`, pid 6316). Les deux répondeurs cohabitent sur 5353 (SO_REUSEADDR). Si `DnsServiceRegister` pose problème, l'alternative est `dnssd.dll` de Bonjour (`DNSServiceRegister` + `TXTRecordCreate`, avec mise à jour possible via `DNSServiceUpdateRecord`).

---

## 3. Serveur RTSP/HTTP (TCP 7000)

Messages texte de type RTSP/1.0 ou HTTP/1.1, avec corps en **plist binaire** (`application/x-apple-binary-plist`) ou en octets bruts. Il faut un parseur/sérialiseur bplist00 (on l'écrit nous-mêmes, c'est simple, ou on prend `plist-cil`, licence MIT).

Méthodes (`rtsp.c:3723-3738`) :

| Méthode / chemin | Rôle | Priorité |
|---|---|---|
| `GET /info` | plist : `features`, `featuresEx`, `statusFlags`, `deviceID`, `pi`, `psi`, `name`, `model`, `pk` (data), `senderAddress`, `initialVolume`, `vv`, `volumeControlType`, formats audio supportés. Base : `plists/get_info_response.xml` | J1 |
| `POST /pair-setup`, `/pair-verify` | Appairage (§4). En-tête `X-Apple-HKP: 4` = transient | J2 |
| `POST /fp-setup` | FairPlay : shairport-sync renvoie **deux réponses figées** (`rtsp.c:1896`). Voir risques. | J2 |
| `POST /configure`, `/pair-add`, `/pair-pin-start` | HomeKit / app Maison. Hors périmètre au départ, on répond 200 ou 501. | — |
| `OPTIONS` | Liste des méthodes | J1 |
| `SETUP` | 2 phases (§5) | J2/J3 |
| `SETPEERS` / `SETPEERSX` | Liste des horloges PTP à suivre (IP) | J4 |
| `RECORD` | Démarrage | J3 |
| `SETRATEANCHORTIME` | Ancre temps PTP ↔ rtpTime, `rate` (bit 0 = lecture/pause) | J3 |
| `FLUSHBUFFERED` | Vidage d'une plage (`flushFromSeq`, `flushUntilSeq`…) lors d'un saut ou d'un changement de piste | J3 |
| `FLUSH`, `SETRATE` | | J3 |
| `SET_PARAMETER` | `volume: -30.0..0.0` (-144 = muet), métadonnées AP1 | J3 |
| `GET_PARAMETER` | `volume` | J3 |
| `POST /feedback` | Keep-alive toutes les ~2 s → 200 | J3 |
| `POST /command` | Métadonnées plist (si bit 50) | J5 |
| `POST /audioMode` | → 200 | J3 |
| `TEARDOWN` | Avec `streams` : ferme le flux ; sans : ferme toute la session | J3 |

Plusieurs connexions RTSP simultanées sont possibles : session principale, connexion « remote control » (`timingProtocol=None`, `isRemoteControlOnly`, stream type 130), etc.

---

## 4. Appairage

### 4.1 Pair-setup transient (HomeKit SRP, `pair_ap/pair_homekit.c`)
* Corps en **TLV8** (type 1 octet, longueur 1 octet, valeurs > 255 fragmentées). Types : 0 Method, 1 Identifier, 2 Salt, 3 PublicKey, 4 Proof, 5 EncryptedData, 6 State, 7 Error, 10 Signature, 19 Flags.
* **M1** (client) : State=1, Method=0, Flags=0x10 (transient).
* **M2** (nous) : State=2, Salt (16 octets aléatoires), PublicKey B (384 octets).
* SRP-6a, groupe **RFC 5054 3072 bits**, hash **SHA-512**, utilisateur `Pair-Setup`, mot de passe **`3939`** (`pair_homekit.c:52,2023,2084`).
* **M3** : State=3, PublicKey A, Proof M1. **M4** : State=4, Proof M2.
* En transient, **le secret partagé est directement la clé de session SRP K (64 octets)**. On n'échange pas de clés Ed25519 et il n'y a pas de pair-verify (`pair_homekit.c:1522`, `rtsp.c:1864`).
* La réponse M4 part **en clair**. Le chiffrement commence avec la requête suivante.

### 4.2 Pair-verify (mode non transient, HomeKit / app Maison)
X25519 éphémère, signature **Ed25519** de `(notre_pk_curve ‖ notre_id ‖ leur_pk_curve)`, sous-TLV chiffré ChaCha20-Poly1305 avec la clé `HKDF-SHA512(ikm=secret ECDH, salt="Pair-Verify-Encrypt-Salt", info="Pair-Verify-Encrypt-Info")` et le nonce `"\0\0\0\0PV-Msg02"`. iOS l'utilise quand l'enceinte a été ajoutée à l'app Maison ; pour le groupage depuis le Centre de contrôle, le transient suffit d'après shairport-sync. **On le prévoit, mais on ne l'implémente qu'en cas de besoin.**

### 4.3 Chiffrement du canal RTSP
* `clé_lecture  = HKDF-SHA512(ikm=K, salt="Control-Salt", info="Control-Write-Encryption-Key", 32)` (ce que le client écrit)
* `clé_écriture = HKDF-SHA512(ikm=K, salt="Control-Salt", info="Control-Read-Encryption-Key", 32)`
* Canal événements (connexion TCP inverse vers `eventPort`) : `"Events-Salt"` + `"Events-Write-Encryption-Key"` (écriture) / `"Events-Read-Encryption-Key"` (lecture) (`pair_homekit.c:2943-2990`, côté serveur canal 3/4).
* **Trame** : `[len : uint16 LE][chiffré : len octets][tag Poly1305 : 16]`, `len ≤ 1024`. AAD = les 2 octets de longueur. Nonce 12 octets = `00 00 00 00` + compteur 64 bits LE, un compteur par sens qui s'incrémente à chaque bloc (`pair_homekit.c:2995-3050`).

---

## 5. SETUP

### 5.1 SETUP n°1 (sans `streams`) — `rtsp.c:2475-2660`
Requête : `timingProtocol` (`PTP` attendu ; `NTP` = vieux expéditeurs, pas supporté ; `None` = télécommande), `timingPeerInfo` {Addresses, ID}, `groupUUID`, `groupContainsGroupLeader`, `deviceID`, `name`, `model`, `macAddress`, `sessionUUID`…
Réponse : `eventPort` (port TCP où l'iPhone se connecte), `timingPort: 0`, `timingPeerInfo: {Addresses: [nos IP], ID: notre IP}`.
→ On met à jour `gid` / `gcgl` dans le mDNS.

### 5.2 SETUP n°2 (`streams: [ … ]`)
Champs de `streams[0]` : `type` (**96** = realtime UDP, **103** = buffered TCP, 130 = remote control), **`shk`** (clé de session audio, 32 octets), `ct` (type de compression : 2 = ALAC, 4 = AAC-LC, 8 = AAC-ELD, 32 = Opus), `audioFormat` (masque de format), `spf` (échantillons par trame : 352 en ALAC, 1024 en AAC), `sr`, `latencyMin`/`latencyMax`…
Réponse : `streams: [{type, dataPort, controlPort, audioBufferSize (8 Mio pour 103)}]`.

Formats (`player.h:154`) : `AAC_44100_F24_2 = 0x16000000`, `AAC_48000_F24_2 = 0x17000000`, `ALAC_48000_S24_2 = 0x15000000`, ALAC 44,1 kHz/16 bits.

---

## 6. Horloge PTP (équivalent NQPTP)

* Le groupe AirPlay 2 utilise **PTP (IEEE 1588v2, profil proche de gPTP)** en **unicast UDP** : port 319 (événements : Sync) et 320 (général : Announce, Follow_Up, Signaling). Un appareil du groupe (iPhone, Apple TV ou HomePod) est le grandmaster.
* `SETPEERS` donne la liste des IP qui participent au groupe. On ne suit que ces horloges.
* **Comportement de NQPTP** (référence de comportement uniquement, code GPL) :
  1. Il écoute 319/320 et horodate chaque paquet **à la réception** avec l'horloge locale monotone.
  2. `Announce` : identité et qualité de l'horloge. On choisit le grandmaster (BMCA simplifié : priority1, clockClass, accuracy, variance, priority2, identity).
  3. `Sync` (2 étapes) + `Follow_Up` : `t_maître = preciseOriginTimestamp + correctionField(Sync + Follow_Up)`.
  4. **Il n'envoie pas de `Delay_Req`.** L'offset vaut `t_maître − t_réception_locale`. Le délai réseau rend toujours cet offset trop petit, d'où un **lissage asymétrique** : une hausse est acceptée tout de suite, une baisse n'est appliquée que très lentement (`jitter/256`) (`nqptp-message-handlers.c:385-490`).
  5. Si une horloge se tait, il lui envoie en unicast une séquence `Announce` « de réveil » (`nqptp.c:455-580`).
  6. Il gère le changement de grandmaster (`grandmasterChangeOffset`) pour éviter un saut de temps.
* **`SETRATEANCHORTIME`** : `networkTimeSecs` + `networkTimeFrac` (fraction 64 bits) dans la base de temps du grandmaster `networkTimeTimelineID`, associés à `rtpTime`.
  Instant local de lecture de l'échantillon `n` = `(anchorNetworkTime − offset_PTP) + (n − anchorRtpTime) / sampleRate + latence_sortie_corrigée`.
  `rate & 1` : 1 = lecture, 0 = pause.

**Sous Windows** : simple UDP en C#. Horodatage à la réception par `Stopwatch.GetTimestamp()` (QPC, résolution d'environ 100 ns) dans un thread de priorité haute qui bloque sur `ReceiveFrom`. On peut l'améliorer avec `SIO_TIMESTAMPING` (horodatage logiciel du noyau, Windows 10 20H1+/11) via `WSAIoctl`. Le filtre asymétrique absorbe la gigue du Wi-Fi, comme sur un Raspberry Pi.

---

## 7. Audio

### 7.1 Buffered (type 103) — le cas habituel avec Apple Music et en groupe
* Connexion TCP sur `dataPort`. Chaque paquet : `[uint16 BE : longueur totale incluant ces 2 octets][en-tête RTP 12 octets][chiffré][tag 16][nonce 8]` (`ap2_buffered_audio_processor.c:247-336`).
* Déchiffrement **ChaCha20-Poly1305 IETF**, clé = `shk`, nonce = `00 00 00 00` + les 8 derniers octets, **AAD = octets 4 à 11 de l'en-tête RTP** (timestamp + SSRC).
* Contenu : **AAC-LC brut** (1024 échantillons, 44,1 ou 48 kHz). On ajoute un en-tête ADTS ou on configure le décodeur avec l'AudioSpecificConfig. L'iPhone envoie bien en avance du temps de lecture (jusqu'à `audioBufferSize`).
* `FLUSHBUFFERED` : supprime les trames dans `[flushFromSeq/TS, flushUntilSeq/TS)`.

### 7.2 Realtime (type 96) — Siri, apps système, certains cas
* UDP `dataPort`. `[RTP 12][chiffré][tag 16][nonce 8]`, même règle d'AAD (octets 4 à 11). Contenu ALAC 352 échantillons, 44,1 kHz, 16 bits (`rtp.c:1624-1672`).
* `controlPort` (UDP) : retransmissions et paquets de contrôle (resend request).

### 7.3 Décodage sous Windows
* **AAC-LC** : décodeur Media Foundation (`CLSID_MSAACDecMFT`, inclus dans Windows) via COM, ou le wrapper MF de **NAudio** (MIT).
* **ALAC** : MFT ALAC de Windows 10+ (`CLSID_CMSALACDecMFT`). En secours : portage C# du décodeur Apple ALAC (Apache 2.0, ~1500 lignes).

### 7.4 Lecture WASAPI à l'horodatage exact
* Mode partagé, piloté par événement, en float 32. `IAudioClock::GetPosition(&pos, &qpcPos)` donne la correspondance « échantillon joué ↔ QPC », donc la même base de temps que le PTP.
* Boucle : pour chaque période, on calcule l'instant local où le prochain échantillon sortira du haut-parleur (`qpcPos` + latence du flux), on le compare à l'instant PTP théorique, et on corrige l'écart :
  * écart > ~5 ms : on saute ou on insère du silence (re-synchronisation dure) ;
  * petit écart / dérive (horloge de la carte son ≠ PTP, typiquement ±50 ppm) : **insertion/suppression d'un échantillon interpolé** tous les N échantillons (comme le « stuffing » de shairport-sync), ou mini-resampler. C'est inaudible sous ~200 ppm.
* **Calage automatique** des sorties virtuelles (VB-Cable + SpatialHub, Sonar…) : leur retard n'est pas déclaré à Windows. `OutputDelayMonitor` compare le son envoyé à celui capté en loopback sur les sorties matérielles (GCC-PHAT, deux mesures concordantes exigées). Mesuré ici : ≈ 170–177 ms avec SpatialHub, variable d'une ouverture à l'autre.
* **Décalage manuel en ms** dans l'interface, pour les sorties dont la latence n'est pas mesurable (Bluetooth, HDMI/AVR).

### 7.5 Volume
`SET_PARAMETER volume: x` avec x dans [-30, 0] dB, -144 = muet. On l'applique en logiciel (gain sur le flux, volume de session WASAPI `ISimpleAudioVolume`), sans toucher au volume système.

---

## 8. Ports et pare-feu (relevé du 15/11/2026 sur ce PC)

| Port | État | Remarque |
|---|---|---|
| UDP 319 / 320 | **Libres** | Service W32Time arrêté (son fournisseur PTP pourrait les prendre). |
| TCP 7000 | **Libre** | |
| UDP 5353 | Occupé par **svchost (mDNS Windows)** et **mDNSResponder (Bonjour Apple)**, aussi Steam | Normal. On ne l'ouvre pas nous-mêmes. |
| Plage dynamique UDP/TCP | 49152–65535 | Ports `eventPort`, `dataPort`, `controlPort`. Plage exclue 50000–50059 (Hyper-V/WinNAT) : à éviter. |
| **Profil réseau Wi-Fi** | **Public** | Par défaut, le pare-feu bloque le trafic entrant en profil Public : passer le Wi-Fi en **Privé**, ou créer des règles pour le profil Public. |
| Interface 192.168.56.1 | Adaptateur VirtualBox host-only | Ne pas l'annoncer dans `timingPeerInfo` / ne pas s'y lier. Il faut choisir l'interface de la route vers l'iPhone. |

Pour limiter la surface d'attaque, les ports dynamiques sont pris dans une **plage fixe configurable (par défaut 7001–7010)** plutôt que dans toute la plage éphémère. Le script de pare-feu ouvre cette plage (voir `scripts/firewall.ps1`).

---

## 9. Risques

| # | Risque | Gravité | Parade |
|---|---|---|---|
| R1 | **iOS appelle `/fp-setup` (FairPlay)** même pour l'audio. **Confirmé le 15/11/2026** (AirPlay/1015.5.1) : juste après le pair-setup transient, iOS envoie `POST /fp-setup` (16 octets, `FPLY` v3, `X-Apple-ET: 32`) et abandonne la connexion sur un 501. shairport-sync répond avec des blobs figés tirés d'un vrai appareil Apple. On ne déchiffre rien, mais **reprendre ces octets pose une question de droit d'auteur** (données Apple, pas code MIT). | Moyenne | J2 : journaliser si `/fp-setup` est appelé. S'il l'est, en discuter avec toi avant de reprendre les blobs. Avec le transient pairing et `shk`, la clé audio ne dépend pas de FairPlay. |
| R2 | **Précision PTP sous Windows** (pas d'horodatage matériel, gigue Wi-Fi, ordonnanceur). | **Haute** (c'est le jalon 4) | Thread haute priorité + `timeBeginPeriod(1)`, filtre asymétrique, `SIO_TIMESTAMPING` si dispo, mesures dans les logs (offset, gigue). Objectif < 20 ms, largement au-dessus de la gigue attendue (~1 ms). |
| R3 | **Latence réelle de la sortie audio inconnue** (USB, HDMI, Bluetooth +100–250 ms). | Haute | `IAudioClock` + `GetStreamLatency`, plus un réglage manuel « décalage (ms) » et une procédure de calibrage à l'oreille. Bluetooth déconseillé. |
| R4 | `DnsServiceRegister` : pas de mise à jour TXT, comportement mal documenté avec plusieurs interfaces, coexistence avec Bonjour. | Moyenne | Ré-enregistrement à chaque changement de `gid`. Repli sur `dnssd.dll` (Bonjour, déjà installé ici). |
| R5 | Feature bits / model refusés par une version future d'iOS. | Moyenne | Copier la configuration éprouvée de shairport-sync. Suivre ses notes de version. |
| R6 | iOS exige le pair-verify HomeKit (app Maison) pour certains usages. | Faible pour le groupage | Prévu en option (§4.2), avec des clés Ed25519 persistantes. |
| R7 | Pare-feu en profil Public, plusieurs interfaces (VirtualBox). | Haute au J1 | Script de pare-feu, sélection d'interface, diagnostic dans l'interface. |
| R8 | **Licences** : nqptp GPL, airplay2-receiver sans licence. | Moyenne | Réimplémentation propre ; seul shairport-sync (MIT) peut être porté, avec attribution. |
| R9 | X25519 / Ed25519 absents de la BCL .NET 8. | Faible | `BouncyCastle.Cryptography` (MIT, 100 % managé). ChaCha20-Poly1305, HKDF et SHA-512 sont dans la BCL (CNG). |
| R10 | Dérive d'horloge de la carte son pendant de longues écoutes. | Moyenne | Correction continue (§7.4), suivie dans les logs. |

---

## 10. Choix techniques

* **Tout en C# / .NET 8, sans Rust.** Justification :
  * Crypto : BCL (`ChaCha20Poly1305`, `HKDF`, `SHA512`, `BigInteger` pour SRP-3072) + BouncyCastle pour X25519/Ed25519. Le débit est faible (quelques centaines de paquets/s).
  * PTP : quelques paquets UDP par seconde. La précision dépend de l'horodatage, pas du langage.
  * Décodage : Media Foundation (natif Windows) par COM.
  * WASAPI : via NAudio ou CsWin32.
  * Ajouter Rust compliquerait le build et la distribution sans gain mesurable. On n'y reviendra que si le GC provoque des coupures audibles malgré `GCSettings.LatencyMode = SustainedLowLatency` et des tampons préalloués.
* **Interface : WPF** (zone de notification via `Hardcodet.NotifyIcon.Wpf`, MIT). Plus simple à distribuer en exe portable que WinUI 3.
* **Tests** : xUnit. Vecteurs RFC 5054 (SRP), RFC 8439 (ChaCha20-Poly1305), RFC 5869 (HKDF), RFC 7748/8032 (X25519/Ed25519), trames TLV8 et bplist issues des logs de shairport-sync et de captures réelles.
