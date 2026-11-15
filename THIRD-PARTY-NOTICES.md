# Notices tierces

## Shairport Sync
Le format des annonces mDNS, la valeur des « features », le contenu de `GET /info` et, aux jalons suivants,
certaines parties du protocole sont adaptés de Shairport Sync (https://github.com/mikebrady/shairport-sync).

**Réponses FairPlay figées** (`src/AirPlay2Win.Core/AirPlay/FairPlaySetup.cs`) : octets repris tels quels de
`rtsp.c` (`handle_fp_setup`) de Shairport Sync. Ce sont des données issues d'échanges avec des appareils Apple,
pas du code original : leur statut au regard du droit d'auteur n'est pas clair. Aucun mécanisme FairPlay n'est
implémenté ni contourné ; ces octets servent seulement à terminer la poignée de main exigée par iOS.

```
Copyright (c) 2014–2026 Mike Brady
Copyright (c) 2011-2013 James Laird

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and
associated documentation files (the "Software"), to deal in the Software without restriction,
including without limitation the rights to use, copy, modify, merge, publish, distribute,
sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or
substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT
NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND
NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES
OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN
CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
```

## BouncyCastle.Cryptography
https://www.bouncycastle.org — licence MIT. Utilisé pour Ed25519 (et X25519 aux jalons suivants).

## NAudio
https://github.com/naudio/NAudio — licence MIT. Utilisé pour WASAPI et l'accès à Media Foundation.

## Algorithme d'horloge (nqptp)
Le comportement de l'horloge PTP (écoute passive, filtre asymétrique) s'inspire de nqptp
(https://github.com/mikebrady/nqptp, GPL v2). Aucun code n'en a été repris : `src/AirPlay2Win.Core/Timing`
est une implémentation indépendante à partir de la norme IEEE 1588.
