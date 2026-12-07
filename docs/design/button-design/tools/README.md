# Mockup generator

Builds `../page-*.html` and `../index.html`: each page shows the real screenshot (`../before-*.jpg`, 1400x900),
then the same screenshot with patches only over the controls that change.

    pip install pillow
    python pages.py ..

- `build.py`: CSS, `shot()` (patches with a background colour sampled from the image), `bar()` and the button helpers.
- `pages.py`: one spec per page. A patch is `box=(x, y, w, h)`; optional `at=(x, y)` says where to sample the colour.

Check the result with headless Edge or Chrome, for example `--headless=new --window-size=1460,2400 --screenshot`.
