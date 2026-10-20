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

## Google Gemma 4 template

`gemma4-google-4d7ae498.jinja` retains the exact official
`google/gemma-4-26B-A4B-it` template at revision
`4d7ae4984b7db7de8f8457170b3f1a419ee76d52`, SHA256
`ae53464bf3be25802b3a5b37def7fd89667067d7577049b3b2d74c4d8de4c6d4`.
The pinned Hugging Face tree identifies its Git blob as
`4741bf6e4132ba23a5537f9d6e74e9a6d613d7cd`; the fixture matches that blob.
This is immutable test input for the exact model-profile identity, not a runtime
template override. Preserve its bytes, including whitespace, when copying it.
