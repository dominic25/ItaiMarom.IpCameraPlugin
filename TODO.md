# Roadmap

Planned work for the IP Camera plugin. The 1.1.0 scope is done. **Next** holds the selected feature
ideas, **Later** holds release work and lower-priority capabilities, and **Future** holds the larger
items.

## 1.1.0

- [x] **Connection test in the camera setup**
  Fetch one frame when the camera entry is submitted and explain a failure precisely: unreachable host,
  401/403, a response that is not JPEG or multipart, or a go2rtc stream that still offers H.265 only.
  Show the reason on the URL field instead of saving a camera that can never produce a picture.
  Cover the check with a fake `HttpMessageHandler` for the reachable and each failure case.
  Decide whether a timeout blocks saving or only warns, since a camera can be temporarily offline.

- [x] **Tap to enlarge**
  A short press opens a modal with the same stream, filling Macro Deck's modal box, which the client
  fixes at about 34rem by 36rem. A plugin cannot make that box true full screen. Add `SupportsFlows` so
  a user's own Short Press flow wins over the default, and allow `flows` in the widget data schema.
  Test the modal session and the flow priority.

- [x] **Offline and state feedback**
  When a producer fails, call `UpdateSessionAsync` with `Reconnecting` and a localized message so the
  widget reads "Camera offline, retrying" instead of showing a frozen frame. After repeated failures,
  report an integration issue per camera with a retry action. Clear both when frames return.

- [x] **Pre-warm on open**
  Start the source in `OpenAsync` and return once the first frame exists, with a timeout below the
  capability invoke timeout. Removes the empty first response from go2rtc and the few seconds of
  "Connecting" after a reconnect. On timeout, refuse with `StreamUnavailable` and a logged reason.

- [x] **Standard widget appearance**
  Declare `AppearanceProperties` for background, label, label colour, font and accent, read them with
  `UiWidgetAppearance.Read`, and draw a label overlay over the video. Add the standard appearance
  section to the widget configuration and allow the keys in the data schema.

## Next

- [x] **Multi-camera widget**
  Add a grid layout to the camera widget, with two or four cells and a camera picker per cell. Each cell
  is its own video stream session, so one tile can show a small camera wall. Reuse the camera picker,
  the fit setting and the appearance handling; keep the single-camera layout as the default. Test the
  four-cell tree, an empty cell, and the modal on a pressed cell.
  The grid is implemented with `layout` (`single`, `split`, `grid`), `camera2`, `camera3` and
  `camera4`. Each cell has its own status overlay and press area, so a press opens that cell's camera;
  the widget's default short-press action still only knows the widget, not the cell, so a custom flow
  cannot tell cells apart.

- [ ] **Camera health page** (issue #2)
  Add an integration page that lists every camera with its state, source type, resolution, last frame
  age, last error and a Test or Retry button. Implemented as a Cameras page with a one-second refresh
  and a Retry button per camera, but removed from the UI for now: Macro Deck renders integration pages
  with the settings typography and a form-width column, so the page looked small next to the page area.
  The view and its tests are still in the source for a later rework, for example as a folder view with
  large camera previews. The raw error is deliberately not shown because ffmpeg messages can contain
  the camera URL.

- [x] **Status overlay**
  Draw a small live indicator and the last frame age on the camera tile, and a clear reconnecting state
  instead of a frozen picture. Expose `LastFrameAt` on the stream, update the overlay once per second
  while the session is open, and make it optional in the widget settings. Implemented with a
  `LastFrameAt` timestamp on `IFrameStream`, an `overlay` widget key that is on for new widgets and off
  for existing ones, and a one-second session tick that updates a small live or reconnecting pill. A
  background opacity slider (0 to 100) controls the dark strip behind it; 0 draws no strip. Tests cover
  the tree, the states, the background and the frame timestamp.

- [x] **Save snapshot action**
  Add an action that writes the current frame as a JPEG. The folder is configurable, with a default
  under the user's Pictures folder and optionally a per-camera override. Use the camera name and a
  timestamp for the file name, create the folder when missing, and return a failed result when there is
  no frame. Prime the stream first if nobody is watching it. Implemented with the action's own folder
  parameter and `Pictures\IP Camera` when empty; the per-camera override is not added yet.

- [x] **Stream quality presets**
  Offer Low, Balanced and High presets per camera, mapping to a frame rate and maximum width, while
  keeping the current custom values. Show the resulting frame rate and width beside the preset and fall
  back to Custom when either is edited. Implemented as a `quality` key in the camera entry; the preset
  overrides the stored frame rate and width at read time, and Custom keeps them.

- [x] **Camera wall folder view**
  Register an `IFolderViewProvider` that replaces a folder's widget grid with the plugin's own drawing,
  so the folder can go edge to edge with no cell gaps, tile faces or per-widget chrome. Offer two views:
  a camera wall with a chosen set of cameras in a configurable grid, and a single camera filling the
  whole folder. Store the camera set, grid, Fill or Fit and labels per folder through the
  `folder-view-config` entry point, keep the qualified view id stable, and declare the `folder` surface
  as `Shared`. A stretched widget still lives inside the grid and is limited by it, so this is the way to
  a real camera page. The user creates the folder and picks the view; the plugin never touches folders
  or navigation, and Macro Deck keeps its own back button. Reuse the video stream provider, pre-warm and
  appearance handling, run one session per cell, and test the view tree, the configuration round trip
  and the conformance run. DoriDeck's piano-keyboard view is the only public reference implementation
  today: https://github.com/Sarti2004/DoriDeck/blob/main/src/PianoFolder/PluginIntegration.cs
  Implemented as one `camera-wall` view with up to four cameras, one or two columns and Fill or Fit; a
  single camera fills the folder. The same view covers both cases.

## Later

- [ ] **Crop panning inside a filled frame** (blocked on Macro Deck) (issue #3)
  `UiVideoStream` crops inside its own element for `Cover`, so a `UiTransform` around it can only move
  the already-cropped picture. Panning cannot reveal the part of the frame the video component hid. A
  movable crop rectangle needs `Zoom` and `OffsetX`/`OffsetY` on the video component itself, the way
  `UiButton` already frames artwork. Track that client capability, then restore the rectangle editor
  and its live preview.

- [x] **ONVIF discovery**
  A setup step that runs WS-Discovery, lists cameras, and fills the snapshot or RTSP URL from the media
  profiles. Needs credentials handling per camera and a decision on how much ONVIF to support.

- [x] **Store identity and branding**
  Keep "Macro Deck" out of the plugin name, package id, namespace, publisher and icon. The Creator
  Guidelines treat those as identity, and a platform name there implies an official product. Keep
  `IP Camera`, `com.itaimarom.ip-camera` and publisher `ItaiMarom`, with a generic camera icon. Use "Macro
  Deck" only in the description and README, as a statement of compatibility, and check the Store
  title, screenshots and icon against the naming and branding rules before submitting. The manifest,
  id, publisher and icon are already compliant; the final Store listing check happens with Publishing.

- [x] **Marketing materials**
  Five 1920x1080 Store screenshots under `store/`, checked by `store/validate.ps1`, plus
  `store/listing.md` with the Store copy. The README uses the hero image and a screenshot table. The
  first set were HTML/CSS mockups and the moderator rejected them under Creator Guidelines section 10;
  they were replaced with real captures of Macro Deck 3 with the plugin installed, using local test
  streams made from stock camera photographs and composed as Store slides.

- [x] **GitHub repository and Store metadata**
  Public repository at https://github.com/dominic25/ItaiMarom.IpCameraPlugin, set in the manifest, with
  the Store badge in the README and the listing copy under `store/`. The publication check is clean.

- [ ] **Store release and submission**
  In the Creator Portal, create the project with the id `com.itaimarom.ip-camera`, connect the repository
  and publish a GitHub release so the workflow builds the package. Then add that build to a submission,
  declare any AI use, and submit it for review.

## Future

- [x] **HLS transport** (issue #4)
  Serve HLS alongside MJPEG, offering it first on clients that play it natively. Implemented for RTSP
  cameras: `FfmpegHlsSource` copies the camera's H.264 or H.265 video into fMP4 segments with ffmpeg
  (`-c:v copy`, no scaling or audio), writing a relative playlist, init segment and two-second
  segments into a per-camera temp folder. The loopback server serves the playlist and whitelisted
  segments to Macro Deck's relay; the provider picks HLS when the client accepts it and falls back to
  MJPEG otherwise or when HLS cannot start. Each producer stops and cleans its folder 20 seconds after
  the last HLS viewer leaves, reports Reconnecting/Active to its sessions, and shows LIVE in the
  overlay and health view without a JPEG frame age. Snapshot and MJPEG cameras stay on MJPEG. The
  advanced setup flow offers **HLS** per RTSP camera (Prefer HLS default, MJPEG only) as the persisted
  `hls` entry key, and every opened session logs `Opened HLS session` or `Opened MJPEG session` with
  the camera name. Covered by provider, config, server and overlay tests plus an ffmpeg fixture skipped
  when ffmpeg is missing; a real HLS-capable client and camera still need a manual check.

- [x] **Camera controls with a chosen camera and Xiaomi miIO**
  Move left, Move right, Move up, Move down, Stop and Night vision auto/on/off actions. Every action has
  an optional camera, so a plain button can control a camera with no tile; leaving it empty keeps the
  old pressed-widget behaviour. ONVIF reads capabilities, the media profile and the video source token,
  then sends `ContinuousMove`, `Stop` and `SetImagingSettings`; the control address can differ from the
  stream address so a relayed camera is still reachable. Xiaomi cameras use the local miIO channel:
  a UDP handshake, AES with the device token, then `set_motor` (one step) and `set_night_mode`. The
  address and token are saved per camera, the token as a secret. Stop is a no-op on Xiaomi because each
  motor command is one step. Tested with a fake SOAP handler and a fake UDP device, and the miIO
  handshake against a real Mi 360; a physical move still needs the device token.

- [x] **A chosen move distance and the anamorphic squeeze**
  A move action and the widget arrows had one fixed step, and an ONVIF press sent ContinuousMove with no
  Stop, so the camera panned until the stop action. A move now takes **Move amount** (actions) or
  **Arrow step** (a widget or a wall), 1 to 10: a Xiaomi camera takes that many motor steps, an ONVIF
  camera moves for 120 ms per unit and the plugin stops it. The stretch a Store user reported on an
  Amcrest was an anamorphic sub stream: a 640x480 or 704x480 frame whose pixel aspect makes it 16:9,
  which a JPEG cannot carry and a browser player therefore draws squeezed. The RTSP pipeline now scales
  to the stream's own display aspect (`h=trunc(ow/dar/2)*2,setsar=1`), verified against a synthetic
  640x480 [SAR 4:3 DAR 16:9] source: the old arguments produced 640x480, the new ones 640x360.
  Not covered: the same squeeze on a snapshot or MJPEG URL, which arrives as finished JPEGs.

- [x] **MJPEG frames from full-range pixels**
  A deck test against a real anamorphic RTSP stream showed the picture arriving and nothing reaching the
  tile: ffmpeg 9 refuses limited-range YUV in its mjpeg encoder ("Non full-range YUV is non-standard")
  and then writes no frame, which surfaced as an offline camera. The arguments now ask swscale for
  `yuvj420p`, and a test pins it. Measured through those arguments: 1280x720 with a square marker at
  1.006 instead of the squeezed 0.75, and the same stream rendered on a live deck tile in the Camera test
  profile at **1.0046** (434x432 px) — so the fix holds all the way to the widget.

- [ ] **Check the ffmpeg build before trusting an RTSP report** (issue #5)
  The gyan 9.1 build hung on a VLC-hosted UDP RTSP stream where the 9.0.1 build delivered frames, so a
  user on a very new ffmpeg can see "offline" for a camera that is fine. Ask a reporter for
  `ffmpeg -version` before chasing the pipeline.

- [x] **An aspect override for a camera that hides its shape**
  A Store user reported that 1.5.4 did not fix their squeeze: their stream carries no usable pixel aspect,
  so the automatic correction had nothing to trust. Advanced camera settings now offer **Picture shape**
  (Auto, 16:9, 4:3, 1:1) and the ffmpeg pipeline scales to the chosen shape — for RTSP, and for an MJPEG
  camera through the `mpjpeg` demuxer. Measured on a 640x480 SAR 1:1 source carrying a 16:9 picture: Auto
  gave 1280x960 with a 0.750 marker, a forced 16:9 gave 1280x720 with 1.000. A snapshot camera is refused
  the setting, because every poll would need its own ffmpeg run.

  Deliberately **no vendor heuristics**: a 704x480 or 640x480 frame is not assumed to be a squeezed 16:9
  picture, because that would stretch a camera that really is 4:3. Auto stays strict and the override is
  the answer, so nothing in the code names a camera model or a stream shape.

- [ ] **An aspect override for a snapshot camera** (issue #6)
  The one kind left out: each poll is a single finished JPEG, so correcting it means an ffmpeg run per
  frame. A pipe-fed filter (`-f image2pipe`) would hold one process per camera; decide whether that cost
  is worth it, or point the user at the camera's MJPEG URL.

- [ ] **A reliable PTZ step, and presets** (issue #7)
  A Store user reports the movement arrows are unreliable on Amcrest, and that only the presets they set
  in the native app are reliable. A move is `ContinuousMove` plus a timed `Stop`, which depends on the
  camera honouring the stop. Use `RelativeMove` for one discrete step, and add `GetPresets` with a
  *Go to preset* action and optional preset buttons on a tile.

- [ ] **Camera controls for vendor APIs** (issue #8)
  Add per-camera control beyond ONVIF and Xiaomi:

  - **Vendor APIs.** Hikvision ISAPI, Axis VAPIX, Dahua CGI and Reolink have PTZ and IR endpoints; add
    one family at a time only where users ask.
  - **Xiaomi settings beyond night mode.** MIoT exposes wide dynamic range, glimmer full colour and
    recording mode (write), plus motion tracking (read). Use local miIO/MIoT with the token stored as a
    secret.

  Shape the remaining controls as actions and optionally a d-pad widget. Keep every control opt-in,
  store credentials as secrets, and make the plugin work unchanged for cameras that only stream.

- [ ] **Camera state as a variable** (issue #9)
  Expose each camera's `online`, last frame age, resolution and frame rate as Macro Deck variables, so a
  user can draw a warning, run an automation or switch folders without a widget on screen. Name a variable
  off the stable entry id rather than the title, which the user renames, and update at most once a second
  without spamming the host while nobody is watching.

- [ ] **Keep the last good frame when the stream drops, as a toggle** (issue #10)
  Show the last delivered frame with its age instead of the offline card, so a dropped stream reads as
  stale rather than broken. It is a setting on the widget, the wall and the modal session, and the age has
  to stay visible: the picture is old and must never look live. A camera that never delivered a frame
  still shows the offline card.

- [ ] **Camera events on the tile** (issue #11, exploratory)
  Subscribe to the ONVIF event service per camera that has control, debounce motion and IR, and map them to
  a button state or a variable so a tile reacts instead of only showing a picture. Opt-in, because a
  subscription keeps a socket busy and some firmware dislikes hard polling. Design waits on checking real
  camera dialects.

- [x] **A cycling tile** (issue #12)
  One tile that rotates through several cameras every few seconds, for a dashboard with room for a tile but
  not a wall. The wall view already proves more than one camera in a view; this adds a camera list and a
  dwell time, opens only the camera on screen, and keeps the overlay and arrows consistent with it.
  Implemented as a **Rotate through the cameras** switch on the one-camera layout (`rotate`), with
  `rotateSeconds` as the dwell (default 10, 3 to 120) and the existing `camera` to `camera4` fields as the
  rotation list, skipping empty ones. Rotation is a switch rather than a fourth layout because a fourth
  layout made the layout field mean two different things, and the switch is hidden for the two- and
  four-camera layouts, where those fields are cells. The tile names one stream at a time: a one-second
  tick writes the next reference into a `UiState`, the running client sees a different reference and
  closes the old session before opening the new one, so the cameras not on screen are never pulled by the
  deck. The overlay, the arrow pad and the press resolve the camera from that state at the moment they
  act, which is why the arrows carry a camera resolver rather than a camera id.

  The camera just left is not stopped at once: `CameraStream` keeps a source running for 20 seconds after
  its last viewer leaves, so a quick return does not pay for a reconnect. **Prepare the next camera**
  (`prefetch`, on by default) covers the other half of the switch by starting the next camera a few
  seconds before the swap through `PrimeAsync`, so the picture is there when the tile moves instead of
  connecting afterwards. Off, the swap shows a short connecting state but only one source runs at a time.

  **Show the camera name** (`overlayName`, off by default) adds the name of the camera on screen to the
  status pill, so a rotating tile says which camera is up. The name comes from the stream the overlay
  already reads, which is why it follows the rotation without extra plumbing.

  The widget settings were reorganised when they outgrew one list: `UiHeading` captions group them as
  Cameras, Picture, Status overlay, Movement arrows and Press, and each field that a layout or a switch
  does not use carries a `VisibleWhen` against that sibling, so the form only shows what applies.
  `UiConfigSection` (a collapsible group) is the better primitive for this but it is newer than SDK 3.0.5,
  so the headings are the version this plugin can ship.
