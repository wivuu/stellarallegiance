# cursor-gen

Draws the Stellar Allegiance mouse cursors procedurally with Pillow — 8x supersampled and
downscaled for clean anti-aliased edges, Void-dark fill with a pale outline. Colors mirror
`client/scripts/ui/DesignTokens.cs` (`Void` and `TextHi`).

```bash
python3 tools/cursor-gen/gen_cursor.py    # requires Pillow
```

Writes two 32x32 PNGs into `client/assets/ui/`: `cursor.png` (angular pointer, hotspot at the tip
`(2, 2)`) and `cursor_ibeam.png` (text-field I-beam, hotspot `(16, 16)`). Both are committed, so
re-run this only when the cursor art itself changes.
