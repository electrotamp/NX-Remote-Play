# Samples 720p frames from recorded gameplay into uint8 arrays for distillation training. Each recording exists three times with the
# same frames: clean (lossless capture) and two H.264 encodes at stream-like bit rates (made with ffmpeg, see the training note).
# usage: distill_game_prep_frames.py OUT_DIR EVERY NAME=CLEAN,LOW,HIGH [NAME=CLEAN,LOW,HIGH ...]
# NAME may end in @N to keep every Nth frame of that recording instead of EVERY (a still camera needs fewer frames).
# Writes OUT_DIR/game_clean.npy, game_low.npy, game_high.npy (N x 720 x 1280 x 3, RGB) and game_labels.txt (one game name per frame).
import sys
import cv2
import numpy as np

out_dir, every = sys.argv[1], int(sys.argv[2])
sets = {'clean': [], 'low': [], 'high': []}
labels = []
for spec in sys.argv[3:]:
    name, paths = spec.split('=', 1)
    name, _, step = name.partition('@')
    step = int(step) if step else every
    caps = [cv2.VideoCapture(p) for p in paths.split(',')]
    if len(caps) != 3 or not all(c.isOpened() for c in caps):
        raise SystemExit('cannot open the three recordings of ' + name)
    i = kept = 0
    while all(c.grab() for c in caps):
        if i % step == 0:
            frames = [c.retrieve()[1] for c in caps]
            if any(f is None or f.shape[:2] != (720, 1280) for f in frames):
                raise SystemExit(name + ': a frame is missing or not 1280x720')
            # a black or flat picture (loading screen, fade) teaches nothing
            if frames[0].std() > 6:
                for key, f in zip(sets, frames):
                    sets[key].append(f[:, :, ::-1].copy())
                labels.append(name)
                kept += 1
        i += 1
    print(name, 'frames read', i, 'kept', kept, flush=True)
for key, frames in sets.items():
    arr = np.stack(frames)
    np.save(f'{out_dir}/game_{key}.npy', arr)
    print('saved', key, arr.shape, round(arr.nbytes / 1e9, 2), 'GB', flush=True)
with open(f'{out_dir}/game_labels.txt', 'w') as f:
    f.write('\n'.join(labels))
