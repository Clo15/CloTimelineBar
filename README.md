# Clo Timeline Bar

A transport bar for [Timeline](https://github.com/IllusionMods/HSPlugins) in Koikatsu and Koikatsu
Sunshine CharaStudio. Play, pause and scrub without opening the Timeline window, plus a camera
button that gives you the view: it turns off the scene's camera tracks and sets the studio's camera menu
to none, and pressing it again puts both back as they were. The bar only appears once the
loaded scene has keyframes, and hides along with the rest of the interface when you press the hide-UI
key. Position, width and opacity are in the plugin settings window (F1) and apply immediately.

Requires BepInEx 5 and Timeline 1.5.6 or newer; install by dropping the DLL for your game into
`BepInEx\plugins\`. Timeline is by Joan6694; the play and pause icons are its own, read from its window
at runtime, and this plugin uses only Timeline's public API. Licensed GPL-3.0.
