# Pulse Reader 1.1.0

**Already using Pulse Reader?** Right-click the tray icon and choose **Check for updates**, then **Update to 1.1.0**. Installed and portable copies keep their package type, settings and downloaded models. Automatic checks run daily unless you turn them off.

**New installation?** Download `PulseReader-1.1.0-win-x64-Setup.exe`. It includes the .NET runtime. On first launch, download the Kokoro model (about 320 MB) or choose an installed Windows voice.

## Follow a conversation while you work

Open a conversation at its newest message and hold **Ctrl + Shift + Space** until you hear the rising tone. Pulse Reader latches onto that window and reads new messages while you work elsewhere. It skips existing history. If you selected text, it reads that first.

- **T3 Code** follows assistant progress and final replies, with better handling of long threads, scrolling and interruptions.
- **Codex** follows assistant updates, final replies and incoming Dot messages.
- **LM Studio** reads the answer. Expand the thinking panel to hear thinking as well.
- **Discord** reads names and messages in channels, threads, direct messages and voice-channel text chats.

Tap the shortcut to read a selection in another window. Monitoring resumes afterwards. Hold the shortcut again in the monitored window to detach.

Other apps and websites may work when Windows exposes a clear conversation feed. Compatibility varies. Pulse Reader can skip messages when the conversation or reading order is unclear. [Request an integration](https://github.com/qdg-main/pulse-reader/issues/new) or contribute a pull request.

## Other improvements

- Kokoro starts long selections sooner by preparing the rest during playback.
- Long links in prose are shortened for speech. Select an address on its own to hear it in full.
- Kokoro reads numbered labels such as “Part 3B” as letters and numbers while retaining measurements in ordinary prose.
- Selection capture better protects the clipboard and avoids copying from a window that has lost focus.

## Downloads and compatibility

Choose `PulseReader-1.1.0-win-x64-Portable.zip` to run without installing. Extract the whole ZIP. The smaller `framework-dependent` installer and portable ZIP require the .NET 10 Windows Desktop Runtime for x64.

The Windows packages are unsigned. Windows may show an unknown-publisher or SmartScreen warning. Compare the SHA-256 hash of your download with its entry in `SHA256SUMS.txt`. The dependency-source ZIP and updater manifest are separate support files.

Tested on Windows 11 x64. Windows 10 was not tested for this release. For interrupted updates, see the [recovery guide](https://github.com/qdg-main/pulse-reader/blob/v1.1.0/docs/updating.md).
