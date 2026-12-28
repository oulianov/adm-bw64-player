The browser host of Blood's `ui.web`, from `pkg/ui/web/js` of Blood 0.0.25. It must have the version of the compiler that builds `ui.wasm`.

Changes:

- `start` takes the address of the module (`module`), can leave the frames to the page (`driven`), and does not run by itself.
- It draws with Canvas 2D only (`useGpu` in `render.js`), which looks the same in every browser, with the opacity of light inks raised to match the native look. Its shaders are left out.
- Texts may be a little wider than the module estimates.
- What `start` returns also has the window (`window`, with the module's `exports` and the surface's `handle`) and `send`.
