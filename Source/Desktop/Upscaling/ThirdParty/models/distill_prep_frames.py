# Samples 720p frames from three Blender Foundation films (CC BY 3.0) into one uint8 array for distillation training.
import cv2, numpy as np, os, sys
SCRATCH = os.path.join(os.path.dirname(os.path.abspath(__file__)), 'training-scratch')
sources = [  # (file, keep every Nth frame, needs downscale to 720p)
    (os.path.join(SCRATCH, 'tears_of_steel_720p.mov'), 72),
    (os.path.join(SCRATCH, 'bbb_sunflower_1080p_30fps_normal.mp4'), 72),
    (os.path.join(SCRATCH, 'sintel_trailer_720p.mp4'), 24),
]
frames, labels = [], []
for path, every in sources:
    cap = cv2.VideoCapture(path)
    i = kept = 0
    while True:
        ok = cap.grab()
        if not ok: break
        if i % every == 0:
            ok, f = cap.retrieve()
            if ok:
                if f.shape[0] != 720:
                    f = cv2.resize(f, (1280, 720), interpolation=cv2.INTER_AREA)
                frames.append(f[:, :, ::-1].copy())   # RGB
                labels.append(path.split('/')[-1].split('_')[0])
                kept += 1
        i += 1
    print(path.split('/')[-1], 'frames read', i, 'kept', kept, flush=True)
arr = np.stack(frames)
np.save(os.path.join(SCRATCH, 'frames720.npy'), arr)
print('saved', arr.shape, arr.nbytes / 1e9, 'GB')
