# YouTube background preview

Historical development proof of concept; not included in installed packages or the solution build. Normal playback now uses Experience's integrated YouTube commands, shared background mask/fades and Controller's typed command editor; see [background commands](../../NETWORKING.md#background-sources-and-fades).
Build with `dotnet build Development/YouTubeBackgroundPreview -c Release`. Run its EXE in a normal Windows desktop session.

The preview opens one full-display YouTube background behind the existing Experience window on the selected display. It uses Google's official IFrame Player API in a normal Chrome app window, with a loopback HTTP page providing the required origin/referrer. No desktop capture, click-through, video extraction, ad blocking or WebView2 sign-in is involved. YouTube's player controls remain available through **Interact**.

This standalone tool supports one active background in total; selecting another display and choosing Play replaces that test session. It remains available for separate authentication experiments. Experience's integrated implementation provides per-display playback and Controller commands. Use a transparent Experience background; do not run G-Force on the same display during this prototype test.

Choose **Sign in**, complete Google sign-in in the dedicated browser, then choose **Play background**. Sign-in temporarily minimizes the target Experience window, restored when playback begins or the preview closes. **Interact** brings the player forward for consent/autoplay prompts; choose Play background afterwards to return it behind Experience. The preview defaults to muted playback, a single-video loop and volume20. Starting again restarts the prototype video; this is not the production command-deduplication behavior.

During playback the control panel minimizes to the taskbar. Restore its taskbar window to adjust settings: this temporarily minimizes Experience on the target display so the transparent overlay does not intercept clicks. Choose Play background to return to presentation. Closing the control panel stops its owned browser and restores Experience.

The dedicated browser profile is stored locally at `%LOCALAPPDATA%/SaftThings/Preview/YouTubeBackground/BrowserProfile`; never publish, synchronize or commit it. It does not borrow or inspect your usual browser's cookies. Only the browser process launched for this dedicated profile is managed. Close the preview to close that browser. Session data remains for the next run. Do not use the dedicated profile concurrently outside this tool.

Google may not recognize Premium in the embedded player because of cookie/privacy restrictions. Signing in alone does not prove ad-free playback. Confirm recognition and observe actual playback before adopting this approach. Autoplay and embedding restrictions remain possible and are reported. No promise is made for DRM content or simultaneous account limits.

The owned browser is launched with Chromium's occluded-window backgrounding disabled to avoid the black-video behavior observed beneath Experience. These options apply only to this separate browser process/profile and do not change your normal browser configuration. They are experimental compatibility flags and need continued verification across browser updates.

The native player fills the display without being captured into Experience, so it has no perspective, polygon warp or chroma key. Existing foreground video/mat layers remain rendered by Experience. The preview does not migrate G-Force's historical visualization-screen model.

## Local validation — November 3, 2026

The prototype builds with zero warnings/errors. Its identity/input checks pass. On ALPHA, the dedicated normal-browser sign-in succeeded and the YouTube homepage visibly displayed the Premium logo. After closing and reopening the owned browser, the embedded video played and its reported position advanced for more than a minute beneath Experience. Full-display presentation and returning from the minimized taskbar controls were checked. No ad was observed during the short playback sample; this does not prove that the embedded player recognizes Premium or that ads will never occur. Premium benefits in the embedded context remain unverified. No cookies or credentials were extracted, and no browser privacy settings were changed. This separate tool is retained as development source; installed applications use the integrated implementation described above.
