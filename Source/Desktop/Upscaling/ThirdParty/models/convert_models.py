"""Builds the ONNX models the neural upscaler ships (run once; the .onnx files are what the app embeds).

Needs: torch, onnx, onnxscript, onnxconverter-common, safetensors. Weights (not stored here, see LICENSES.txt for sources):
  realesr-animevideov3.pth                (Real-ESRGAN v0.2.5.0 release, BSD-3)
  2xNomosUni_compact_multijpg_ldl.safetensors, 2xHFA2kAVCCompact.safetensors   (huggingface.co/Phips, CC BY 4.0)
Each result takes a 1x3xHxW FP16 picture (0..1, planar RGB) of any size and returns the 2x picture, 1x3x2Hx2W.
"""
import os
import sys
import tempfile
import torch
import torch.nn as nn
import torch.nn.functional as F
import onnx
from onnxconverter_common import float16


class SRVGGNetCompact(nn.Module):
    # Real-ESRGAN's SRVGGNetCompact (BSD-3, from BasicSR): 3x3 convolutions with PReLU, a pixel shuffle and a nearest-neighbour skip
    def __init__(self, num_feat=64, num_conv=16, upscale=4):
        super().__init__()
        self.upscale = upscale
        self.body = nn.ModuleList()
        self.body.append(nn.Conv2d(3, num_feat, 3, 1, 1))
        self.body.append(nn.PReLU(num_parameters=num_feat))
        for _ in range(num_conv):
            self.body.append(nn.Conv2d(num_feat, num_feat, 3, 1, 1))
            self.body.append(nn.PReLU(num_parameters=num_feat))
        self.body.append(nn.Conv2d(num_feat, 3 * upscale * upscale, 3, 1, 1))
        self.upsampler = nn.PixelShuffle(upscale)

    def forward(self, x):
        out = x
        for layer in self.body:
            out = layer(out)
        return self.upsampler(out) + F.interpolate(x, scale_factor=self.upscale, mode='nearest')


class Exact2x(nn.Module):
    # a 4x network is brought to exactly 2x by a 2x2 average inside the graph, so less has to be copied back
    def __init__(self, net, pool):
        super().__init__()
        self.net, self.pool = net, pool

    def forward(self, x):
        out = self.net(x)
        return F.avg_pool2d(out, 2) if self.pool else out


# height and width are left open: the networks only use convolutions, so one model serves 720p, 1080p and any other size
DYNAMIC = {'input': {2: 'height', 3: 'width'}, 'output': {2: 'height2', 3: 'width2'}}


def load_state(path):
    if path.endswith('.safetensors'):
        from safetensors.torch import load_file
        return load_file(path)
    state = torch.load(path, map_location='cpu')
    return state['params'] if 'params' in state else state


def export(weights, out_path):
    state = load_state(weights)
    convs = sorted(int(k.split('.')[1]) for k in state if k.endswith('.weight') and state[k].ndim == 4)
    num_feat = state['body.0.weight'].shape[0]
    upscale = int(round((state['body.%d.weight' % convs[-1]].shape[0] / 3) ** 0.5))
    net = SRVGGNetCompact(num_feat, len(convs) - 2, upscale)
    net.load_state_dict(state, strict=True)
    model = Exact2x(net.eval(), pool=upscale == 4).eval()
    with tempfile.TemporaryDirectory() as tmp:
        fp32 = os.path.join(tmp, 'model.onnx')
        torch.onnx.export(model, torch.rand(1, 3, 720, 1280), fp32, input_names=['input'], output_names=['output'], opset_version=17, do_constant_folding=True,
                          dynamic_axes=DYNAMIC, dynamo=False)
        half = float16.convert_float_to_float16(onnx.load(fp32), keep_io_types=False)
    onnx.save(half, out_path)
    print(out_path, 'feat', num_feat, 'convs', len(convs) - 2, 'upscale', upscale)


if __name__ == '__main__':
    export(sys.argv[1], sys.argv[2])
