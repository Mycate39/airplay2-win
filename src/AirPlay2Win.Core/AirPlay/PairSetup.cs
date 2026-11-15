using AirPlay2Win.Core.Crypto;
using AirPlay2Win.Core.Logging;

namespace AirPlay2Win.Core.AirPlay;

/// <summary>
/// Pair-setup HomeKit, côté accessoire, en mode transient (M1 → M4).
/// En transient, le secret partagé est directement la clé de session SRP K (64 octets) ;
/// il n'y a ni échange de clés Ed25519 (M5/M6) ni pair-verify.
/// Référence : pair_ap/pair_homekit.c, server_setup_request1/2 et response1/2 (MIT).
/// </summary>
public sealed class PairSetup
{
    public const string Username = "Pair-Setup";
    public const string TransientPin = "3939";
    private const byte FlagTransient = 0x10;

    private readonly string _tag;
    private Srp6aServer? _srp;

    public bool IsTransient { get; private set; }

    /// <summary>Secret partagé (K), défini quand M4 a réussi.</summary>
    public byte[]? SharedSecret { get; private set; }

    public PairSetup(string tag) => _tag = tag;

    /// <summary>Traite un message TLV et renvoie la réponse TLV.</summary>
    public byte[] Handle(byte[] body)
    {
        var req = Tlv8.Decode(body);
        var state = req.GetByte(TlvType.State);
        Log.Debug(_tag, $"pair-setup reçu : {req}");

        return state switch
        {
            1 => HandleM1(req),
            3 => HandleM3(req),
            5 => Fail(6, TlvError.Unavailable, "M5 reçu : appairage HomeKit complet (non transient) pas encore géré"),
            _ => Fail((byte)((state ?? 0) + 1), TlvError.Unknown, $"état pair-setup inattendu : {state}"),
        };
    }

    private byte[] HandleM1(Tlv8 req)
    {
        if (req.GetByte(TlvType.Method) is not 0)
            return Fail(2, TlvError.Unknown, $"méthode inattendue : {req.GetByte(TlvType.Method)}");

        IsTransient = req.GetByte(TlvType.Flags) == FlagTransient;
        if (!IsTransient)
            Log.Warn(_tag, "M1 sans le drapeau transient : iOS veut un appairage HomeKit complet (prévu plus tard). On tente quand même avec le PIN 3939.");

        _srp = new Srp6aServer(SrpGroup.HomeKit3072, Username, TransientPin);
        var resp = new Tlv8()
            .Add(TlvType.State, 2)
            .Add(TlvType.Salt, _srp.Salt)
            .Add(TlvType.PublicKey, _srp.PublicBBytes);
        Log.Info(_tag, $"pair-setup M1 → M2 (transient={IsTransient}, B {_srp.PublicBBytes.Length} octets)");
        return resp.Encode();
    }

    private byte[] HandleM3(Tlv8 req)
    {
        if (_srp is null) return Fail(4, TlvError.Unknown, "M3 reçu sans M1");

        var a = req.Get(TlvType.PublicKey);
        var m1 = req.Get(TlvType.Proof);
        if (a is null || a.Length > SrpGroup.HomeKit3072.NLength || m1 is not { Length: 64 })
            return Fail(4, TlvError.Unknown, $"M3 invalide (A {a?.Length ?? 0} octets, preuve {m1?.Length ?? 0} octets)");

        var m2 = _srp.VerifyClient(a, m1);
        if (m2 is null)
            return Fail(4, TlvError.Authentication, "preuve SRP M1 incorrecte (PIN ou calcul SRP faux)");

        if (IsTransient) SharedSecret = _srp.SessionKey;
        Log.Info(_tag, $"pair-setup M3 → M4 : preuve SRP valide ✔ (secret partagé {_srp.SessionKey!.Length} octets)");
        return new Tlv8().Add(TlvType.State, 4).Add(TlvType.Proof, m2).Encode();
    }

    private byte[] Fail(byte state, byte error, string reason)
    {
        Log.Warn(_tag, $"pair-setup échoue : {reason} (erreur TLV {error})");
        return new Tlv8().Add(TlvType.State, state).Add(TlvType.Error, error).Encode();
    }
}
