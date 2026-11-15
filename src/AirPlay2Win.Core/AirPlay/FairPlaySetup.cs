using AirPlay2Win.Core.Logging;

namespace AirPlay2Win.Core.AirPlay;

/// <summary>
/// Réponses à POST /fp-setup (poignée de main FairPlay v3).
///
/// PROVENANCE ET STATUT : ces octets sont repris tels quels de shairport-sync (rtsp.c, handle_fp_setup,
/// projet sous licence MIT), avec l'accord explicite de l'utilisateur (15/11/2026). Ce sont des
/// réponses figées issues d'échanges avec de vrais appareils Apple : ce n'est pas du code, et leur
/// statut au regard du droit d'auteur n'est pas clair (cf. risque R1 de docs/PROTOCOLE.md).
/// Tout est isolé dans ce fichier pour pouvoir le retirer facilement.
///
/// Aucun calcul FairPlay n'est fait : iOS exige juste que la poignée de main aboutisse.
/// La clé audio arrive ensuite en clair dans le canal déjà chiffré (champ « shk » du SETUP).
///
/// Format de la requête : « FPLY » + version (octet 4, = 3) + type (octet 5, = 1)
/// + séquence (octet 6 : 1 = étape 1, 3 = étape 2) ; à l'étape 1 l'octet 14 donne le « mode » (0 à 3).
/// </summary>
public static class FairPlaySetup
{
    private static readonly byte[][] Step1Replies =
    [
        Convert.FromHexString("46504c59030102000000008202000f9f3f9e0a2521dbdf312ab2bfb29e8d232b6376a8c818701d22ae93d82737feaf9db4fdf41c2dba9d1f49caaabf6591ac1f7bc6f7e0663d21afe01565953eab81f418ceed095adb7c3d0e254909a79831d49c3982973434facb42c63a1cd911a6fe941a8a6d4a743b46c3a7649e44c78955e49d8155009549c4e2f7a3f6d5ba"),
        Convert.FromHexString("46504c5903010200000000820201cf32a25714b2524f8aa0ad7af164e37bcf4424e200047efc0ad67afcd95ded1c2730bb591b962ed63a9c4ded88ba8fc78de64d91ccfd5c7b56da88e31f5cceafc7431995a01665a54e1939d25b94db64b9e45d8d063e1e6af07e9656162b0efa404275ea5a44d9591c7256b9fbe6513898b80227721988571650942ad946688a"),
        Convert.FromHexString("46504c5903010200000000820202c169a352eeed35b18cdd9c58d64f16c1519a89eb5317bd0d4336cd68f638ff9d016a5b52b7fa9216b2b65482c78444118121a2c7fed83db7119e9182aad7d18c7063e2a457555910af9e0efc76347d164043807f581ee4fbe42ca9dedc1b5eb2a3aa3d2ecd59e7eee70b3629f22afd161d877353ddb99adc8e07006e56f850ce"),
        Convert.FromHexString("46504c59030102000000008202039001e1727e0f57f9f5880db104a6257a23f5cfff1abbe1e93045251afb97eb9fc0011ebe0f3a81df5b691d76acb2f7a5c708e3d328f56bb39dbde5f29c8a17f481487e3ae863c678325422e6f78e166d18aa7fd636258bce28726f661f738893ce44311e4be6c0535193e5ef72e8686233729c227d820c999445d89246c8c359"),
    ];

    private static readonly byte[] Step2Header = Convert.FromHexString("46504c590301040000000014");
    private const int Step2SuffixLength = 20;

    /// <summary>Renvoie la réponse à envoyer, ou null si la requête n'est pas reconnue.</summary>
    public static byte[]? Respond(byte[] request, string tag)
    {
        if (request.Length < 15 || request[0] != (byte)'F' || request[1] != (byte)'P' || request[2] != (byte)'L' || request[3] != (byte)'Y')
        {
            Log.Warn(tag, $"fp-setup : requête non reconnue ({Log.Hex(request)})");
            return null;
        }

        byte version = request[4], type = request[5], seq = request[6];
        if (version != 3 || type != 1)
            Log.Warn(tag, $"fp-setup : version {version} / type {type} inattendus (on tente quand même)");

        switch (seq)
        {
            case 1:
            {
                var mode = request[14];
                if (mode > 3)
                {
                    Log.Warn(tag, $"fp-setup étape 1 : mode {mode} inconnu");
                    return null;
                }
                Log.Info(tag, $"fp-setup étape 1 (mode {mode}) → réponse figée de {Step1Replies[mode].Length} octets");
                return Step1Replies[mode];
            }
            case 3:
            {
                if (request.Length < Step2SuffixLength)
                    return null;
                var reply = new byte[Step2Header.Length + Step2SuffixLength];
                Step2Header.CopyTo(reply, 0);
                request.AsSpan(request.Length - Step2SuffixLength).CopyTo(reply.AsSpan(Step2Header.Length));
                Log.Info(tag, $"fp-setup étape 2 ({request.Length} octets reçus) → en-tête + 20 derniers octets");
                return reply;
            }
            default:
                Log.Warn(tag, $"fp-setup : séquence {seq} inattendue");
                return null;
        }
    }
}
