# AirPlay2Win — instructions pour Claude

## Langue
**Toujours répondre en français**, dans le chat comme dans les résumés, les questions et les messages de fin de tâche. Les commentaires de code, les messages de commit et la documentation du dépôt sont aussi en français, sauf les identifiants de code (en anglais).

## Projet
Récepteur **AirPlay 2 audio** natif pour Windows 10/11. Le PC apparaît comme une enceinte sur l'iPhone, groupable avec un HomePod et synchronisée avec lui via PTP.
Le protocole, les licences des références et les risques sont décrits dans [docs/PROTOCOLE.md](docs/PROTOCOLE.md) : le lire avant de toucher au code réseau, crypto ou audio.

## Contraintes
- 100 % natif Windows : pas de WSL, Cygwin ni Docker.
- C# / .NET 8, interface en WPF (icône dans la zone de notification). Rust en FFI seulement si c'est justifié par une mesure.
- Dépendances : BCL (ChaCha20-Poly1305, HKDF, SHA-512, BigInteger), BouncyCastle (X25519/Ed25519), Media Foundation (AAC/ALAC), WASAPI (NAudio ou CsWin32).
- mDNS via `DnsServiceRegister` (Windows), repli possible sur `dnssd.dll` de Bonjour.

## Licences (important)
- **shairport-sync** (MIT) : portage autorisé, avec attribution dans `THIRD-PARTY-NOTICES.md`.
- **nqptp** (GPL v2) : **ne jamais copier de code**, seulement s'inspirer de son comportement.
- **openairplay/airplay2-receiver** (aucune licence) : **ne jamais copier de code**, lecture seule.
- Réponses FairPlay `/fp-setup` : reprises de shairport-sync avec l'accord de l'utilisateur (15/11/2026), **uniquement** dans `FairPlaySetup.cs`. Ne pas en ajouter ailleurs.

## Méthode
- Avancer par jalons : 1 visible sur l'iPhone → 2 appairage → 3 son en single-room → 4 groupe synchronisé avec le HomePod (< 20 ms d'écart) → 5 interface et finitions. **Un commit par jalon.**
- Logs détaillés à chaque étape du protocole.
- Tests unitaires (xUnit) pour la crypto et le parsing, avec des vecteurs de test (RFC 5054, 8439, 5869, 7748, 8032, captures réelles).
- En cas de blocage, le dire clairement et proposer une alternative plutôt qu'inventer un comportement du protocole.

## Environnement local
- Wi-Fi en profil **Public** : règles de pare-feu via `scripts/firewall.ps1` (option `-IncludePublic`).
- Adaptateur VirtualBox 192.168.56.1 : ne pas l'annoncer ni s'y lier.
- Ports dynamiques de l'app : plage fixe 7001–7010 (doit correspondre au script de pare-feu).
