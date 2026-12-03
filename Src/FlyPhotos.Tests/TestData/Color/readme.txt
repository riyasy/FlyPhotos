Colour management (#86) fixtures, copied from the study corpus (docs/work/086-color-management/benchmarks, "gen").

Images: five 64 px patches, sRGB (255,0,0) (0,255,0) (0,0,255) (128,128,128) (230,120,40), converted by LittleCMS into
the profile named in the file name and tagged with it. Converted back to sRGB, each patch centre must give those values.
"untagged" carries no profile; "-alpha" has alpha 128; "-3pages" has three pages; "-anim" is an animation.
"not-an-image.jpg" is 300 zero bytes.
"adobe-exif.jpg" is adobe-v2.jpg with its APP segments (the profile too) replaced by an EXIF block (ColorSpace 0xFFFF,
Interop index "R03"): how a camera marks Adobe RGB. "uncalibrated.jpg" is the same without the Interop index.

Profiles (*.icc): Compact ICC Profiles by Clinton Ingram, CC0 (https://github.com/saucecontrol/Compact-ICC-Profiles).
