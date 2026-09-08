# Native video fixtures

Synthetic, silent FFmpeg test sources; no third-party media. Created with FFmpeg
8.0.1. Tests run the installed ffprobe against these committed containers.
From the repository root, reproduce in an empty temporary directory and compare
metadata (container encoder metadata may differ across FFmpeg builds):

```bash
ffmpeg -nostdin -v error -f lavfi -i testsrc2=size=64x48:rate=4:duration=1 -an -c:v libx264 -threads 1 -pix_fmt yuv420p video-view.mp4
ffmpeg -nostdin -v error -f lavfi -i testsrc2=size=64x48:rate=4:duration=1 -an -c:v libvpx-vp9 -threads 1 video-view.webm
ffmpeg -nostdin -v error -f lavfi -i anullsrc=r=8000:cl=mono -t 0.25 -c:a aac video-view.audio.mp4
ffmpeg -nostdin -v error -i video-view.mp4 -map 0:v -map 0:v -c copy video-view.multiple.mp4
ffmpeg -nostdin -v error -f lavfi -i color=size=64x48:rate=1:duration=121 -an -c:v libx264 -threads 1 video-view.long.mp4
```
