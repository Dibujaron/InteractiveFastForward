# Interactive Fast Forward

A Railroader mod that replaces the gray fast-forward screen with a live, full-screen map. You watch your trains run while time flies.

## What it does
- **Full-screen map:** when fast forward starts, the map fills the whole screen under the game's HUD. It isn't a window. The 3D camera turns off behind it, as it does under the stock gray screen, so fast forward runs at full speed.
- **Smooth transitions:** at the start, a cover with a small spinner hides the map rebuild, then dissolves to reveal the map. At the end, the 3D view warms up under the map before the map fades away.
- **Silence:** the game's sound fades out while the map is up and comes back with the 3D view. Otherwise you'd hear whatever is around the hidden 3D camera. Your sound settings aren't changed.
- **Smooth icons:** each map icon continues along its recent motion between the game's position updates, which evens out the uneven steps of fast-forward movement.
- **Follow all (default):** the map pans and zooms smoothly to keep every waypoint loco in view, leaving room for the status card. If you drag or scroll, it switches to free view. Click **Follow all** to turn it back on.
- **Follow one:** each loco row has an eye button that tracks that loco. You can still zoom while following one. Dragging switches to free view, and clicking the eye again goes back to Follow all.
- **Map clicks:** clicking a car's icon on the map works as it does in the map window.
- **Status card** (top-left, at the game's UI scale):
  - a live clock and day, plus the current speed multiplier (×42);
  - one row per waypoint loco with its speed, distance to go, location and a progress bar;
  - a clickable **Esc · Stop**.
- When fast forward ends because a loco reached its last waypoint, the 3D view comes back over that loco. If you stop it yourself, the view stays where it was.
- When fast forward ends, the 3D view comes back underneath and the map fades away. If the map window was open before, it reopens.

## How it works
- The stock `FastForwardSession.ShowStatus` posts a `FadeOut` message. `FadeOutController` handles it by showing the full-screen progress panel and disabling `Camera.main`. The simulation keeps running underneath.
- A transpiler on `ShowStatus` sends that `StateManager.ApplyLocal` call to the mod, which always drops it. `Start` calls `ShowStatus` once before the overlay is up, so dropping it only while the overlay is up would let the first gray screen through.
- A postfix on `FastForwardSession.Start` brings up the overlay. It borrows the game's map camera (`MapBuilder.mapCamera`) and points it at a screen-sized render texture. That texture is drawn with the map window's own composite shader on a canvas below all game UI. Once the map fully covers the screen, `Camera.main` is turned off.
- Transitions are staged: the cover goes up, the camera turns off, the map is built behind the cover, then the cover dissolves. When fast forward stops, the camera comes back on under the opaque map, and the map fades once frames settle. Fade steps are capped per frame, so a long frame pauses a fade instead of skipping it.
- Postfixes on `Car.UpdateMapIconPosition`/`OffsetMapIconPosition` feed an icon smoother. It estimates each icon's velocity from its last two real positions, extrapolates between updates and blends out the error.
- Locos that briefly drop off the waypoint list stay framed for a few seconds, and the framing zooms out quickly but in slowly with a small dead zone, so the view doesn't flicker.
- Postfixes on `Stop`/`Dispose` restore the camera, map camera target, zoom and position.
- A prefix on `MapWindow.Toggle` makes the map key do nothing during fast forward.

## Building
Copy `Paths.user.example` to `Paths.user`, then run `dotnet build InteractiveFastForward/InteractiveFastForward.csproj`. The mod folder is assembled in `build/Mods/InteractiveFastForward` (or wherever `ModOutputDir` in `Paths.user` points). Copy that folder into `<Railroader>/Mods/`.
