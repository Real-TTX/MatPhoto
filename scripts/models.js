#!/usr/bin/env node
// Downloads the models into src/MatPhoto/models (for a developer; the Dockerfile downloads them into the image itself):
//   YuNet (face detection, MIT) and SFace (face recognition, Apache 2.0) of the OpenCV model zoo, https://github.com/opencv/opencv_zoo;
//   the image model of the inbox (step 4 of docs/INBOX-RULES.md): CLIP ViT-B/32 int8 (OpenAI, MIT; ONNX of Xenova) and the multilingual text encoder of
//   sentence-transformers clip-ViT-B-32-multilingual-v1 (Apache 2.0) – about 225 MB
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
    file: 'clip_vit_b32_vision_int8.onnx',
    url: 'https://huggingface.co/Xenova/clip-vit-base-patch32/resolve/6b7c523703ae26e39be4b03774966f8571c7f523/onnx/vision_model_int8.onnx',
    sha256: '0ab0c1b3ace708e539633af1744d5a95247fe4e14d3e08ff197ef82a6cb9bd93',
  },
  {
    file: 'clip_multilingual_text_quint8.onnx',
    url: 'https://huggingface.co/sentence-transformers/clip-ViT-B-32-multilingual-v1/resolve/58edf8cada9e398793dca955574a48cbb7f18be2/onnx/model_quint8_avx2.onnx',
    sha256: 'fbc8fbeaa5237d96bd1bf430057c70d34de8334a463e933a5faa305f6caeed9c',
  },
  {
    file: 'clip_multilingual_dense.safetensors',
    url: 'https://huggingface.co/sentence-transformers/clip-ViT-B-32-multilingual-v1/resolve/58edf8cada9e398793dca955574a48cbb7f18be2/2_Dense/model.safetensors',
    sha256: 'd12568dc7300970a4d3dbb49068ad16cd89b99840b74b026f8e48071e9414f74',
  },
  {
    file: 'clip_multilingual_vocab.txt',
    url: 'https://huggingface.co/sentence-transformers/clip-ViT-B-32-multilingual-v1/resolve/58edf8cada9e398793dca955574a48cbb7f18be2/vocab.txt',
    sha256: 'fe0fda7c425b48c516fc8f160d594c8022a0808447475c1a7c6d6479763f310c',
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
