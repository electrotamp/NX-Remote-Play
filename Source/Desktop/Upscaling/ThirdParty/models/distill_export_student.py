"""Exports a distilled student (distill_train_student.py) as an ONNX model that takes and returns bytes: 1x3xHxW uint8 RGB in (any size),
1x3x2Hx2W uint8 RGB out, with the network itself in FP16. Bytes halve the data copied to and from the card compared with FP16.
usage: distill_export_student.py FEAT CONVS STUDENT.pt OUT.onnx"""
import os
import sys
import onnx
import torch
import torch.nn as nn
sys.path.insert(0, '.')
from convert_models import SRVGGNetCompact, DYNAMIC


class Bytes(nn.Module):
    def __init__(self, net):
        super().__init__()
        self.net = net

    def forward(self, x):
        y = self.net(x.to(torch.float16) * (1.0 / 255.0))
        return (y.clamp(0, 1) * 255.0 + 0.5).to(torch.uint8)


feat, convs, weights, out = int(sys.argv[1]), int(sys.argv[2]), sys.argv[3], sys.argv[4]
net = SRVGGNetCompact(feat, convs, 2)
net.load_state_dict(torch.load(weights, map_location='cpu'), strict=True)
model = Bytes(net.half().cuda().eval()).eval()
torch.onnx.export(model, torch.randint(0, 255, (1, 3, 720, 1280), dtype=torch.uint8, device='cuda'), out, input_names=['input'], output_names=['output'], opset_version=17,
                  dynamic_axes=DYNAMIC, dynamo=False)
# the exporter may keep the weights in a side file; put them inside the model so it is one self-contained file
model_proto = onnx.load(out)
onnx.save(model_proto, out)
if os.path.exists(out + '.data'):
    os.remove(out + '.data')
print('exported', out)
