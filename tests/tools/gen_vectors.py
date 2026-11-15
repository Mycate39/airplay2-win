# Implémentation Python indépendante (client SRP HomeKit + HKDF + trames HAP) pour produire des vecteurs de test.
import hashlib, hmac, struct
from cryptography.hazmat.primitives.ciphers.aead import ChaCha20Poly1305
N=int("FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74020BBEA63B139B22514A08798E3404DDEF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7EDEE386BFB5A899FA5AE9F24117C4B1FE649286651ECE45B3DC2007CB8A163BF0598DA48361C55D39A69163FA8FD24CF5F83655D23DCA3AD961C62F356208552BB9ED529077096966D670C354E4ABC9804F1746C08CA18217C32905E462E36CE3BE39E772C180E86039B2783A2EC07A28FB5C55DF06F4C52C9DE2BCBF6955817183995497CEA956AE515D2261898FA051015728E5A8AAAC42DAD33170D04507A33A85521ABDF1CBA64ECFB850458DBEF0A8AEA71575D060C7DB3970F85A6E1E4C7ABF5AE8CDB0933D71E8C94E04A25619DCEE3D2261AD2EE6BF12FFA06D98A0864D87602733EC86A64521F2B18177B200CBBE117577A615D6C770988C0BAD946E208E24FA074E5AB3143DB5BFCE0FD108E4B82D120A93AD2CAFFFFFFFFFFFFFFFF",16)
g=5; L=384
H=lambda *p: hashlib.sha512(b''.join(p)).digest()
b2n=lambda b:int.from_bytes(b,'big')
n2b=lambda n:n.to_bytes((n.bit_length()+7)//8,'big')
pad=lambda n:n.to_bytes(L,'big')
I=b"Pair-Setup"; P=b"3939"
salt=bytes.fromhex("a1b2c3d4e5f60718293a4b5c6d7e8f90")
a=b2n(bytes.fromhex("11"*32)); b=b2n(bytes.fromhex("22"*32))
k=b2n(H(pad(N),pad(g)))
x=b2n(H(salt,H(I+b":"+P)))
v=pow(g,x,N)
B=(k*v+pow(g,b,N))%N
A=pow(g,a,N)
u=b2n(H(pad(A),pad(B)))
S_client=pow((B-k*pow(g,x,N))%N, a+u*x, N)
S_server=pow(A*pow(v,u,N)%N, b, N)
assert S_client==S_server
K=H(n2b(S_client))
hx=bytes(i^j for i,j in zip(H(n2b(N)),H(n2b(g))))
M1=H(hx,H(I),salt,n2b(A),n2b(B),K)
M2=H(n2b(A),M1,K)
print("SALT",salt.hex()); print("PRIV_A",n2b(a).hex()); print("PRIV_B",n2b(b).hex())
print("PUB_A",n2b(A).hex()); print("PUB_B",n2b(B).hex()); print("K",K.hex()); print("M1",M1.hex()); print("M2",M2.hex())
def hkdf(ikm,salt,info,l=32):
    prk=hmac.new(salt,ikm,hashlib.sha512).digest(); t=b''; okm=b''; i=1
    while len(okm)<l: t=hmac.new(prk,t+info+bytes([i]),hashlib.sha512).digest(); okm+=t; i+=1
    return okm[:l]
cw=hkdf(K,b"Control-Salt",b"Control-Write-Encryption-Key"); cr=hkdf(K,b"Control-Salt",b"Control-Read-Encryption-Key")
print("CTRL_WRITE",cw.hex()); print("CTRL_READ",cr.hex())
# trame : l'émetteur chiffre 2 messages avec Control-Write ; le 2e fait 1500 octets (2 blocs)
def frames(key,msgs):
    c=ChaCha20Poly1305(key); out=b''; ctr=0
    for m in msgs:
        for off in range(0,len(m),1024):
            blk=m[off:off+1024]; aad=struct.pack('<H',len(blk)); nonce=b'\0'*4+struct.pack('<Q',ctr); ctr+=1
            out+=aad+c.encrypt(nonce,blk,aad)
    return out
m1=b"SETUP rtsp://192.168.1.163/123 RTSP/1.0\r\nCSeq: 5\r\nContent-Length: 0\r\n\r\n"
m2=bytes(i%251 for i in range(1500))
print("FRAMES",frames(cw,[m1,m2]).hex())
print("REPLY",frames(cr,[b"RTSP/1.0 200 OK\r\nCSeq: 5\r\nContent-Length: 0\r\n\r\n"]).hex())
# Paquet audio AirPlay 2 : [RTP 12][chiffré][tag 16][nonce 8], AAD = octets 4..11 du RTP, clé = shk
shk=bytes(range(32))
rtp=bytes.fromhex('8060')+struct.pack('>HII',1234,0x00ABCDEF,0x11223344)
payload=bytes((i*7)%256 for i in range(300))
pnonce=bytes.fromhex('0102030405060708')
ct=ChaCha20Poly1305(shk).encrypt(b'\0'*4+pnonce,payload,rtp[4:12])
print("AUDIO_SHK",shk.hex()); print("AUDIO_PACKET",(rtp+ct+pnonce).hex()); print("AUDIO_PAYLOAD",payload.hex())
