#!/bin/bash
# Makes ThixPhoto's (and MatPhoto's) shared synthetic video fixtures. Run in a throwaway linuxserver/ffmpeg container.
set -euo pipefail
cd /out
F="ffmpeg -hide_banner -loglevel error -y"
# a moving gradient, a white flash on frame 9 of every second (0.6 s, 1.6 s, ...) and a beep at the same times over a quiet tone:
# the A/V sync can be measured (flash frame vs beep)
GRAD="gradients=s=176x144:r=15:c0=0x1d3557:c1=0xe76f51:c2=0x2a9d8f:nb_colors=3:speed=0.03:d=3"
FLASH="drawbox=x=0:y=0:w=iw:h=ih:color=white:t=fill:enable='eq(mod(n\,15)\,9)'"
BEEP="aevalsrc='0.12*sin(2*PI*440*t)+0.5*sin(2*PI*1000*t)*between(mod(t+0.4\,1)\,0\,0.1)':s=8000:d=3"

# 1 H.263 + AMR-NB 3GP, 3 s, 176x144 with SAR 1:1 (the muxer writes pasp 1:1)
$F -f lavfi -i "$GRAD,$FLASH" -f lavfi -i "$BEEP" -c:v h263 -b:v 80k -g 15 -c:a libopencore_amrnb -ar 8000 -ac 1 -b:a 12.2k -shortest h263-amr.3gp
# 2 H.263 v1 with SAR 12:11, as QCIF phones show it (176x144 coded, displayed 192x144); AMR beside it
$F -f lavfi -i "gradients=s=176x144:r=15:c0=0x264653:c1=0xf4a261:speed=0.03:d=2,$FLASH,setsar=12/11" -f lavfi -i "aevalsrc='0.2*sin(2*PI*660*t)':s=8000:d=2" -c:v h263 -b:v 64k -g 30 -c:a libopencore_amrnb -ar 8000 -ac 1 -b:a 12.2k -shortest h263v1-sar1211.3gp
# the colour block (top: a known colour, bottom: moving test pattern)
COLOUR="color=c=0xC04020:s=320x90:r=RATE:d=DUR[a];testsrc2=s=320x90:r=RATE:d=DUR[b];[a][b]vstack"
# 3 MJPEG (full range yuvj) + PCM u8 AVI, 2 s at 10 fps
$F -f lavfi -i "$(echo ${COLOUR//RATE/10} | sed "s/DUR/2/g")" -f lavfi -i "sine=f=500:sample_rate=11025:d=2" -filter_complex "[0:v]format=yuvj422p[v]" -map "[v]" -map 1:a -c:v mjpeg -q:v 10 -c:a pcm_u8 -ac 1 -t 2 mjpeg-pcm.avi
# 4 H.264 (BT.709, limited range) + AAC MOV, 3 s at 25 fps, keyframes every 30 frames
$F -f lavfi -i "$(echo ${COLOUR//RATE/25} | sed 's/DUR/3/g')" -f lavfi -i "sine=f=440:sample_rate=48000:d=3" -vf "scale=out_color_matrix=bt709:out_range=tv,format=yuv420p" -c:v libx264 -preset veryfast -crf 30 -g 30 -keyint_min 30 -sc_threshold 0 -colorspace bt709 -color_primaries bt709 -color_trc bt709 -color_range tv -c:a aac -b:a 48k -ac 2 -movflags +faststart h264-aac.mov
# the rotation fixtures: a red corner at the top left of a 320x180 frame
$F -f lavfi -i "testsrc2=s=320x180:r=25:d=1,drawbox=x=0:y=0:w=60:h=40:color=red:t=fill" -f lavfi -i "sine=f=440:sample_rate=48000:d=1" -c:v libx264 -preset veryfast -crf 32 -pix_fmt yuv420p -c:a aac -b:a 32k -ac 1 -movflags +faststart rotbase.mp4
# 5 display matrices (the INPUT option before -i, stream copy)
$F -display_rotation -90 -i rotbase.mp4 -c copy h264-rot-90.mp4
$F -display_rotation 90 -i rotbase.mp4 -c copy h264-rot90.mp4
$F -display_rotation 180 -i rotbase.mp4 -c copy h264-rot180.mp4
rm rotbase.mp4
# 6 no audio
$F -f lavfi -i "testsrc2=s=320x180:r=25:d=1" -c:v libx264 -preset veryfast -crf 32 -pix_fmt yuv420p -movflags +faststart h264-noaudio.mp4
# 7 audio only (a voice memo of a phone)
$F -f lavfi -i "aevalsrc='0.3*sin(2*PI*440*t)':s=8000:d=2" -c:a libopencore_amrnb -ar 8000 -ac 1 -b:a 12.2k amr-audio-only.3gp
# 8 VFR: 10 frames at 25 fps, then 10 frames at 10 fps
$F -f lavfi -i "testsrc2=s=320x180:r=25:d=0.8" -vf "setpts='if(lt(N\,10)\,N*0.04\,0.4+(N-10)*0.1)/TB'" -fps_mode passthrough -frames:v 20 -c:v libx264 -preset veryfast -crf 32 -pix_fmt yuv420p -video_track_timescale 1000 -movflags +faststart h264-vfr.mp4
# 9 WMV2 + WMA2
$F -f lavfi -i "testsrc2=s=320x240:r=15:d=2" -f lavfi -i "sine=f=440:sample_rate=22050:d=2" -c:v wmv2 -b:v 300k -c:a wmav2 -b:a 32k -ac 1 wmv2-wma2.wmv
# 10 MTS: H.264 interlaced (top field first, 25i from 50p with motion), AC-3, start time from the muxer
$F -f lavfi -i "testsrc2=s=320x180:r=50:d=2" -f lavfi -i "sine=f=440:sample_rate=48000:d=2" -vf "tinterlace=interleave_top,setfield=tff" -c:v libx264 -preset veryfast -crf 30 -pix_fmt yuv420p -flags +ildct+ilme -x264-params interlaced=1:tff=1 -r 25 -c:a ac3 -b:a 64k -ac 2 -f mpegts h264-interlaced.mts
# 11 WebM without duration (written to a pipe, like MediaRecorder)
$F -f lavfi -i "testsrc2=s=320x180:r=15:d=2" -f lavfi -i "sine=f=440:sample_rate=48000:d=2" -c:v libvpx -b:v 200k -c:a libopus -b:a 32k -f webm pipe:1 > vp8-opus-noduration.webm
# 12 truncated MOV: moov at the end, cut off
$F -f lavfi -i "testsrc2=s=320x180:r=25:d=2" -c:v libx264 -preset veryfast -crf 32 -pix_fmt yuv420p truncated-full.mov
head -c $(( $(stat -c %s truncated-full.mov) * 6 / 10 )) truncated-full.mov > truncated.mov
rm truncated-full.mov
# 13 an empty file
: > empty.mp4
# 14 MTS whose AC-3 sound changes from 5.1 to 2.0 midway (two transport streams one after the other)
$F -f lavfi -i testsrc2=s=160x90:r=25:d=1 -f lavfi -i "sine=f=440:sample_rate=48000:d=1" -filter_complex "[1:a]pan=5.1|c0=c0|c1=c0|c2=c0|c3=c0|c4=c0|c5=c0[a]" -map 0:v -map "[a]" -c:v libx264 -preset veryfast -crf 34 -pix_fmt yuv420p -c:a ac3 -b:a 96k -f mpegts a.ts
$F -f lavfi -i testsrc2=s=160x90:r=25:d=1 -f lavfi -i "sine=f=660:sample_rate=48000:d=1" -map 0:v -map 1:a -c:v libx264 -preset veryfast -crf 34 -pix_fmt yuv420p -c:a ac3 -ac 2 -b:a 64k -output_ts_offset 1 -f mpegts b.ts
cat a.ts b.ts > ac3-layout-change.mts
rm a.ts b.ts
chmod 644 *
sha256sum $(ls | grep -v make.sh | grep -v SHA256SUMS | grep -v probe.txt) > SHA256SUMS
for f in *.3gp *.avi *.mov *.mp4 *.wmv *.mts *.webm; do
  echo "== $f $(stat -c %s $f) bytes" >> probe.txt
  ffprobe -hide_banner -v error -show_entries format=format_name,duration,start_time:stream=index,codec_name,width,height,sample_aspect_ratio,r_frame_rate,start_time,duration,field_order,color_space,color_range,sample_rate:stream_side_data=rotation -of compact "$f" >> probe.txt 2>&1 || true
done
