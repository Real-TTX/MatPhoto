#!/usr/bin/env node
// Downloads the models into src/MatPhoto/models (for a developer; the Dockerfile downloads them into the image itself):
//   YuNet (face detection, MIT) and SFace (face recognition, Apache 2.0) of the OpenCV model zoo, https://github.com/opencv/opencv_zoo;
//   the image model of the inbox (step 4 of docs/INBOX-RULES.md, chosen by docs/INBOX-MODEL-TEST.md): Google's SigLIP 2 base patch16-224 (Apache 2.0;
//   ONNX of onnx-community) – the picture model in fp16, the text model in q4f16, Gemma's SentencePiece – about 633 MB
//   node scripts/models.js
// Each file is checked against its SHA-256; a file that is there and right is not downloaded again.
const fs = require('fs');
const path = require('path');
const crypto = require('crypto');

const models = [
  {
    file: 'face_detection_yunet_2023mar.onnx',
    url: 'https://github.com/opencv/opencv_zoo/raw/main/models/face_detection_yunet/face_detection_yunet_2023mar.onnx',
    sha256: '8f2383e4dd3cfbb4553ea8718107fc0423210dc964f9f4280604804ed2552fa4',
  },
  {
    file: 'face_recognition_sface_2021dec.onnx',
    url: 'https://github.com/opencv/opencv_zoo/raw/main/models/face_recognition_sface/face_recognition_sface_2021dec.onnx',
    sha256: '0ba9fbfa01b5270c96627c4ef784da859931e02f04419c829e83484087c34e79',
  },
  {
    file: 'siglip2_b16_224_vision_fp16.onnx',
    url: 'https://huggingface.co/onnx-community/siglip2-base-patch16-224-ONNX/resolve/dedd1e35000301332db9d8d769b3c0f9d5af72ad/onnx/vision_model_fp16.onnx',
    sha256: 'a1959f7bd3993a607e48839f6d01e25b876fe76afda301b028b78eef68aabd95',
  },
  {
    file: 'siglip2_b16_224_text_q4f16.onnx',
    url: 'https://huggingface.co/onnx-community/siglip2-base-patch16-224-ONNX/resolve/dedd1e35000301332db9d8d769b3c0f9d5af72ad/onnx/text_model_q4f16.onnx',
    sha256: '596e67924c3d4b15d30f7532d892da13cfe26fbc229b4442a911bfce16498154',
  },
  {
    file: 'siglip2_tokenizer.model',
    url: 'https://huggingface.co/onnx-community/siglip2-base-patch16-224-ONNX/resolve/dedd1e35000301332db9d8d769b3c0f9d5af72ad/tokenizer.model',
    sha256: '61a7b147390c64585d6c3543dd6fc636906c9af3865a5548f27f31aee1d4c8e2',
  },
];

const target = path.join(__dirname, '..', 'src', 'MatPhoto', 'models');
const hash = data => crypto.createHash('sha256').update(data).digest('hex');

(async () => {
  fs.mkdirSync(target, { recursive: true });
  for (const m of models) {
    const file = path.join(target, m.file);
    if (fs.existsSync(file) && hash(fs.readFileSync(file)) === m.sha256) { console.log(`${m.file}: there`); continue; }
    const response = await fetch(m.url);
    if (!response.ok) throw new Error(`${m.file}: HTTP ${response.status}`);
    const data = Buffer.from(await response.arrayBuffer());
    if (hash(data) !== m.sha256) throw new Error(`${m.file}: the checksum does not match`);
    fs.writeFileSync(file, data);
    console.log(`${m.file}: ${(data.length / 1048576).toFixed(1)} MB`);
  }
})().catch(e => { console.error(e.message); process.exit(1); });
