# Génère des vecteurs ALAC (352 échantillons/trame) et AAC-LC (1024) à partir d'un sinus 440 Hz,
# avec ffmpeg/ffprobe, en conservant les frontières de paquets. Usage : python gen_audio_vectors.py <sortie> (ffmpeg et ffprobe dans le PATH)
import json, os, subprocess, sys, tempfile
import shutil
out = sys.argv[-1]
ff = shutil.which('ffmpeg'); fp = shutil.which('ffprobe')
def dump(codec_args, container, name):
    with tempfile.TemporaryDirectory() as d:
        f = os.path.join(d, 'a.' + container)
        subprocess.run([ff, '-v', 'error', '-f', 'lavfi', '-i', 'sine=frequency=440:sample_rate=44100:duration=0.5',
                        '-ac', '2', '-ar', '44100'] + codec_args + [f], check=True)
        j = json.loads(subprocess.run([fp, '-v', 'error', '-print_format', 'json', '-show_packets', '-show_data',
                                       '-show_streams', f], check=True, capture_output=True).stdout)
    def hexdump_to_hex(s):
        # lignes « 00000000: 0011 2233 ...  ascii »
        return ''.join(''.join(line.split(':', 1)[1].split('  ')[0].split()) for line in s.strip().split('\n'))
    extradata = hexdump_to_hex(j['streams'][0].get('extradata', '')) if j['streams'][0].get('extradata') else ''
    with open(os.path.join(out, name), 'w') as o:
        o.write('# genere par tests/tools/gen_audio_vectors.py (ffmpeg, sinus 440 Hz, 44,1 kHz stereo)\n')
        o.write('EXTRADATA ' + extradata + '\n')
        for p in j['packets']:
            o.write('PACKET ' + hexdump_to_hex(p['data']) + '\n')
    print(name, 'extradata', len(extradata)//2, 'octets,', len(j['packets']), 'paquets')
dump(['-c:a', 'alac', '-sample_fmt', 's16p', '-frame_size', '352'], 'm4a', 'alac_352_sine440.txt')
dump(['-c:a', 'aac', '-profile:a', 'aac_low', '-b:a', '256k'], 'm4a', 'aac_lc_sine440.txt')
