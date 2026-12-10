# syntax=docker/dockerfile:1

# ---------------------------------------------------------------------------
# Build stage
# ---------------------------------------------------------------------------
# The build runs on the builder's own platform: the published app is portable (no native host), so the arm64 image needs no emulation here.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG Channel=local
ARG BuildNumber=0
ARG BuildDate=
WORKDIR /src

# Restore first (better layer caching).
COPY ["global.json", "Directory.Build.props", "./"]
COPY ["src/MatPhoto/MatPhoto.csproj", "src/MatPhoto/"]
RUN dotnet restore "src/MatPhoto/MatPhoto.csproj"

COPY src src

# The models of the face recognition (OpenCV model zoo: YuNet, MIT; SFace, Apache 2.0), checked by their SHA-256.
ADD --chmod=644 --checksum=sha256:8f2383e4dd3cfbb4553ea8718107fc0423210dc964f9f4280604804ed2552fa4 \
    https://github.com/opencv/opencv_zoo/raw/main/models/face_detection_yunet/face_detection_yunet_2023mar.onnx /models/face_detection_yunet_2023mar.onnx
ADD --chmod=644 --checksum=sha256:0ba9fbfa01b5270c96627c4ef784da859931e02f04419c829e83484087c34e79 \
    https://github.com/opencv/opencv_zoo/raw/main/models/face_recognition_sface/face_recognition_sface_2021dec.onnx /models/face_recognition_sface_2021dec.onnx
# The image model of the inbox (docs/INBOX-RULES.md, step 4): CLIP ViT-B/32 int8 (OpenAI, MIT; ONNX of Xenova) and the multilingual text encoder of
# sentence-transformers (Apache 2.0), pinned to their commits, checked by their SHA-256.
ADD --chmod=644 --checksum=sha256:0ab0c1b3ace708e539633af1744d5a95247fe4e14d3e08ff197ef82a6cb9bd93 \
    https://huggingface.co/Xenova/clip-vit-base-patch32/resolve/6b7c523703ae26e39be4b03774966f8571c7f523/onnx/vision_model_int8.onnx /models/clip_vit_b32_vision_int8.onnx
ADD --chmod=644 --checksum=sha256:fbc8fbeaa5237d96bd1bf430057c70d34de8334a463e933a5faa305f6caeed9c \
    https://huggingface.co/sentence-transformers/clip-ViT-B-32-multilingual-v1/resolve/58edf8cada9e398793dca955574a48cbb7f18be2/onnx/model_quint8_avx2.onnx /models/clip_multilingual_text_quint8.onnx
ADD --chmod=644 --checksum=sha256:d12568dc7300970a4d3dbb49068ad16cd89b99840b74b026f8e48071e9414f74 \
    https://huggingface.co/sentence-transformers/clip-ViT-B-32-multilingual-v1/resolve/58edf8cada9e398793dca955574a48cbb7f18be2/2_Dense/model.safetensors /models/clip_multilingual_dense.safetensors
ADD --chmod=644 --checksum=sha256:fe0fda7c425b48c516fc8f160d594c8022a0808447475c1a7c6d6479763f310c \
    https://huggingface.co/sentence-transformers/clip-ViT-B-32-multilingual-v1/resolve/58edf8cada9e398793dca955574a48cbb7f18be2/vocab.txt /models/clip_multilingual_vocab.txt

# Fall back to today's date when BuildDate is not supplied, so the version never ends in "-".
RUN BUILD_DATE="${BuildDate:-$(date -u +%Y%m%d)}" && \
    dotnet publish "src/MatPhoto/MatPhoto.csproj" \
    -c Release -o /app/publish --no-restore \
    -p:UseAppHost=false \
    -p:Channel=$Channel -p:BuildNumber=$BuildNumber -p:BuildDate=$BUILD_DATE && \
    # the image is Linux: the native libraries of the other systems (ONNX Runtime, ImageMagick) are not needed
    rm -rf /app/publish/runtimes/win-* /app/publish/runtimes/osx-* /app/publish/runtimes/linux-musl-* /app/publish/runtimes/android* /app/publish/runtimes/ios*

# ---------------------------------------------------------------------------
# Runtime stage (ASP.NET Core base image)
# ---------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime

LABEL org.opencontainers.image.title="MatPhoto" \
      org.opencontainers.image.description="Fotos und Videos aus deinen Speichern (NAS, SMB, WebDAV): Alben als Ordner, Listen, Orte, Duplikate und ein kluger Import" \
      org.opencontainers.image.source="https://github.com/Real-TTX/MatPhoto"

# ffmpeg reads the videos (their facts and a frame for the thumbnail); libgomp1 is the OpenMP of ImageMagick (Magick.NET brings ImageMagick itself, with HEIC and RAW)
RUN apt-get update \
    && apt-get install -y --no-install-recommends ffmpeg libgomp1 \
    && rm -rf /var/lib/apt/lists/*

WORKDIR /app

ENV ASPNETCORE_URLS=http://+:4830 \
    HTTP_PORTS="" \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_gcServer=0 \
    TZ=Europe/Berlin

EXPOSE 4830

COPY --from=build /app/publish .
COPY --from=build /models ./models

# One volume for what the app keeps in files: the keys that protect the sessions, the cache of the thumbnails (unless a storage holds it), the uploads of an import.
# The database is the other container. /storage is where folders of the NAS are mounted (bind mounts) for storages of the kind "Local folder".
RUN mkdir -p /data/keys /data/cache /data/import /data/tmp /storage && chown -R $APP_UID:$APP_UID /data
VOLUME /data
USER $APP_UID

# The app checks itself on /api/health (200 for ok and degraded, 503 for down), so the image needs no curl.
HEALTHCHECK --interval=30s --timeout=8s --start-period=30s --retries=3 \
    CMD ["dotnet", "MatPhoto.dll", "--healthcheck"]

ENTRYPOINT ["dotnet", "MatPhoto.dll"]
