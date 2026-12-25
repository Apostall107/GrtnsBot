"""Builds src/audio/*.ogg from recorded CC0 sounds.
Usage: python3 tools/make_audio.py <path to a checkout of github.com/Robj1925/free-sfx-library>
Needs numpy and ffmpeg. The ship does not need this script to run: finished sounds are already in src/audio."""
import subprocess, sys, os
import numpy as np
SR = 48000
root = os.path.join(sys.argv[1], "sounds"); L = "lavender-cc0-sounds/"
out = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "src", "audio")
rng = np.random.default_rng(4)

def load(p, rate=1.0, start=0, dur=None):
    a = ["ffmpeg", "-v", "error", "-ss", str(start)] + (["-t", str(dur)] if dur else []) + ["-i", os.path.join(root, p), "-ac", "1", "-ar", str(SR), "-f", "f32le", "-"]
    x = np.frombuffer(subprocess.run(a, capture_output=True, check=True).stdout, "<f4").astype(float)
    if rate != 1: x = np.interp(np.arange(0, len(x) - 1, rate), np.arange(len(x)), x)
    return x
def filt(x, lo=0, hi=1e9, order=2):
    X = np.fft.rfft(x, len(x) + 4096); f = np.fft.rfftfreq(len(x) + 4096, 1 / SR) + 1e-6
    g = 1 / np.sqrt(1 + (f / hi) ** (2 * order)) * (1 / np.sqrt(1 + (lo / f) ** (2 * order)) if lo else 1)
    return np.fft.irfft(X * g)[:len(x)]
def trim(x, thr=.02):
    i = np.flatnonzero(np.abs(x) > thr * np.abs(x).max()); return x[max(0, i[0] - 100):i[-1] + 1]
def fade(x, a=.003, b=.03):
    x = x.copy(); n, m = int(a * SR), int(b * SR); x[:n] *= np.linspace(0, 1, n); x[-m:] *= np.linspace(1, 0, m); return x
def peak(x, v=.7): return x * v / np.abs(x).max()
def rms(x, v): return x * v / np.sqrt((x ** 2).mean())
def hall(x, sec=1.6, wet=.35, hi=3500):
    n = int(sec * SR); ir = filt(rng.standard_normal(n) * np.exp(-5.5 * np.arange(n) / n), 60, hi); ir /= np.sqrt((ir ** 2).sum())
    m = len(x) + n; w = np.fft.irfft(np.fft.rfft(x, m) * np.fft.rfft(ir, m), m); y = np.zeros(m); y[:len(x)] = x; return y + w * wet
def mix(dur, *parts):
    y = np.zeros(int(dur * SR))
    for at, x, v in parts: i = int(at * SR); n = min(len(x), len(y) - i); y[i:i + n] += x[:n] * v
    return y
def loop(x, dur, cross=1.5):
    """Seamless loop: the tail is cross-faded into the head."""
    n, c = int(dur * SR), int(cross * SR)
    while len(x) < n + c:                                     # short source: extend it with the same cross-fade
        k = min(c, len(x) // 3); t = np.linspace(0, np.pi / 2, k); x = np.concatenate([x[:-k], x[-k:] * np.cos(t) + x[:k] * np.sin(t), x[k:]])
    t = np.linspace(0, np.pi / 2, c); y = x[:n].copy(); y[:c] = y[:c] * np.sin(t) + x[n:n + c] * np.cos(t); return y
def save(name, x, kbps=64):
    x = np.clip(x, -.98, .98).astype("<f4")
    subprocess.run(["ffmpeg", "-v", "error", "-y", "-f", "f32le", "-ar", str(SR), "-ac", "1", "-i", "-", "-c:a", "libopus", "-b:a", f"{kbps}k", os.path.join(out, name + ".ogg")], input=x.tobytes(), check=True)

fans, em = L + "bb - Fans and Drones (Jul 2021)/", L + "Micro Pack - NazdyNate - Electromagnetic Sounds/NazdyNate "
sf, s50, l30, v2 = L + "sci-fi-sounds/Audio/", L + "50-cc0-sci-fi-sfx/", L + "30-cc0-sfx-loops/", L + "100-cc0-sfx-2/sfx100v2_"
wm, imp, rpg, wf, smol = L + "100-CC0-wood-metal-SFX/", L + "kenney_impactsounds/Audio/", L + "kenney_rpgaudio/Audio/", L + "warfork-cc0/sounds/", L + "bb - Smol Mechanisms (May 2021)/"

# ---- background of each compartment ----
D = 14
fan = lambda n, rate=1, **k: loop(rms(filt(load(fans + n + ".wav", rate, 5, 24 * rate), k.get("lo", 25), k.get("hi", 9000)), .1), D)
rumble = loop(rms(filt(load(sf + "spaceEngineLow_002.ogg", .5), 22, 160), .1), D, 1.2)
bed = {
  "amb_deck": [(fan("Furnace Fan"), 1), (fan("Large Fan", .8), .6), (rumble, .8)],
  "amb_corridor": [(fan("Air Vent"), 1), (fan("Bathroom Fan", .7), .4), (rumble, .6)],
  "amb_engine": [(fan("Outdoor AC Unit", .8), 1), (loop(rms(filt(load(sf + "engineCircular_001.ogg", .5), 30, 700), .1), D, 1.2), .7), (rumble, 1)],
  "amb_hangar": [(fan("Large Fan", .6, hi=2500), 1), (loop(rms(filt(load(sf + "spaceEngineSmall_003.ogg", .5), 30, 500), .1), D, 1.2), .5), (rumble, .7)],
  "amb_crew": [(fan("Refridgerator"), 1), (fan("Bathroom Fan", hi=2500), .3), (rumble, .3)],
  "amb_comms": [(fan("Computer Fan"), 1), (fan("Small Fan"), .5), (loop(rms(filt(load(em + "- EM Room Noise 1.wav"), 100, 3000), .1), D), .35), (rumble, .3)],
  "amb_armory": [(fan("Dehumidifier"), 1), (fan("Air Vent", .8), .4), (rumble, .5)],
  "amb_reception": [(fan("Small Fan"), .7), (fan("Air Vent", 1.15), .8), (rumble, .35)],
}
for n, parts in bed.items(): save(n, rms(sum(x * v for x, v in parts), .09), 72)
save("hum_panel", rms(loop(filt(load(em + "- Computer Monitor 3.wav", 1, 0, 7.5), 90, 2600), 5, 1), .06), 56)
save("hum_reactor", rms(loop(filt(load(v2 + "loop_machine_04.ogg", .5), 30, 1400), 8, 1), .1), 64)
save("hum_servers", rms(loop(filt(load(em + "-Computer Tower 1.wav"), 150, 5000), 6, 1), .05), 56)

# ---- steps: recorded steps on metal over a dull heel hit ----
for i in range(6):
    m = trim(load(wf + f"world/ft_step_met{i % 3 + 1}.ogg", (1, 1.04, .96, .9, .94, 1.08)[i]), .04); h = filt(trim(load(imp + f"footstep_concrete_00{i % 5}.ogg", .8)), 45, 900)
    save(f"step{i + 1}", fade(hall(mix(.45, (0, peak(m), .8), (0, peak(h), .5)), .5, .18), b=.1) * .75, 56)

# ---- doors ----
bolt = lambda k: hall(mix(.6, (0, peak(filt(load(imp + f"impactMetal_heavy_00{k}.ogg", .55), 40, 5000)), 1), (.012, peak(filt(load(rpg + "metalLatch.ogg", .6), 100, 6000)), .5)), .8, .3)
steam = fade(filt(load(v2 + "air_01.ogg", .8), 250, 6500), .02, .6)
motor = lambda d, r: fade(loop(rms(filt(load(sf + "engineCircular_002.ogg", r), 35, 900), .16), d, .8), .5, .5)
grind = lambda d: fade(loop(rms(filt(load(l30 + "rolling.ogg", .4), 40, 1500), .13), d, .4), .4, .4)
slam = hall(mix(1.6, (0, peak(filt(load(imp + "impactPlate_heavy_004.ogg", .55), 28, 3500)), 1), (0, peak(filt(load(wm + "metal_slam_01.ogg", .5), 40, 2500)), .7), (.01, peak(filt(load(sf + "lowFrequency_explosion_001.ogg"), 28, 300)), .7)), 1.8, .4)
save("door_open", peak(fade(mix(4.6, (.25, bolt(0), .55), (.43, bolt(2), .5), (.61, bolt(3), .55), (.79, bolt(1), .6), (.95, peak(steam), .28), (1.15, motor(2.2, .42), 1), (1.2, grind(2.1), 1), (3.15, peak(slam), .75)), b=.5), .85), 80)
save("door_close", peak(fade(mix(3.8, (0, motor(1.8, .45), 1), (0, grind(1.7), 1), (1.6, peak(slam), .9), (1.95, bolt(1), .5), (2.1, bolt(3), .5), (2.0, peak(steam), .12)), b=.5), .8), 80)
save("deny", peak(hall(mix(.95, (0, peak(filt(load("kenney-interface-sounds/error_006.wav", .75), 40, 1800)), 1), (.34, peak(filt(load("kenney-interface-sounds/error_006.wav", .62), 40, 1500)), 1)), .7, .25), .7), 56)

# ---- instruments ----
for i, n in enumerate(["terminal_03", "terminal_05", "terminal_06", "terminal_07", "beep_03", "misc_06"]): save(f"beep{i + 1}", fade(peak(filt(trim(load(s50 + n + ".ogg", .85)), 150, 4200), .5)), 48)
for i in range(4): save(f"key{i + 1}", fade(peak(filt(trim(load(smol + f"Click Button {i + 1}.wav", .85)), 80, 7000), .7)), 56)
save("switch", fade(peak(mix(.5, (0, peak(trim(load(smol + "Spring Loaded Blade 1.wav", .8))), .8), (0, peak(filt(load("kenney-interface-sounds/switch_006.wav"), 50, 2500)), .6)), .7)), 56)
save("hover", fade(peak(filt(trim(load("kenney-interface-sounds/tick_001.wav", .7)), 200, 4500), .4), b=.008), 48)
save("saved", peak(filt(load("kenney-interface-sounds/confirmation_001.wav", .8), 120, 3500), .5), 56)
save("lever", peak(hall(mix(1.0, (0, peak(filt(load(smol + "Ratchet Muted 2.wav", .6), 100, 5000)), .6), (.7, peak(filt(load(wm + "metal_slam_01.ogg", .7), 50, 3000)), 1)), .8, .3), .7), 56)
save("power", peak(fade(filt(load(sf + "forceField_001.ogg", .45), 40, 2500), .05, .4), .6), 56)
save("bell", peak(hall(filt(load("kenney-interface-sounds/select_006.wav", .9), 200, 5000), 1, .2), .5), 56)

# ---- the hull and space ----
far = lambda x, w=1.1: fade(peak(hall(x, 3, w, 1200), .6), .05, 1)
save("hull1", far(filt(load(rpg + "creak1.ogg", .2), 60, 900)), 56)
save("hull2", far(filt(load(wm + "metal_sheet_03.ogg", .16), 50, 700)), 56)
save("hull3", far(filt(load(rpg + "creak3.ogg", .13), 50, 800)), 56)
save("thud1", far(filt(load(v2 + "metal_hit_01.ogg", .6), 35, 500)), 48)
save("thud2", far(filt(load(sf + "impactMetal_003.ogg", .5), 35, 500)), 48)
save("vent", fade(peak(filt(load(v2 + "air_01.ogg", .6), 200, 2600), .35), .2, 1.2), 48)
n = 7; e = np.sin(np.linspace(0, np.pi, n * SR)) ** 2
save("flyby", peak(fade(loop(rms(filt(load(sf + "thrusterFire_001.ogg", .6), 28, 500), .2), n, 1) * e), .7), 64)
save("boom", peak(fade(hall(filt(load(sf + "lowFrequency_explosion_000.ogg", .6), 25, 220), 2.5, .6, 400), b=1), .6), 56)
save("jets", peak(fade(loop(rms(filt(load(sf + "thrusterFire_000.ogg", .8), 30, 1800), .2), 5, .8), .8, 1.8), .7), 64)
