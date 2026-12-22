# Draws icon.ico: a straw-hatted fighter with a cloak in the wind. Author: PZA. GPLv3 or later.
import sys
from PIL import Image, ImageDraw
S = 1024
def draw(small):
    im = Image.new("RGBA", (S, S)); d = ImageDraw.Draw(im)
    d.rounded_rectangle((16, 16, S-16, S-16), 190, fill=(34, 36, 40, 255), outline=(200, 128, 48, 255), width=44 if small else 26)
    d.ellipse((190, 130, 850, 790), fill=(200, 128, 48, 255))                                           # the sun behind
    ink, cloak, straw = (24, 25, 28, 255), (122, 40, 44, 255), (236, 214, 164, 255)
    d.polygon([(470, 410), (610, 400), (760, 520), (930, 560), (850, 640), (900, 740), (740, 730), (620, 800), (520, 700)], fill=cloak)
    d.polygon([(400, 420), (600, 410), (620, 640), (600, 700), (700, 890), (600, 890), (500, 730), (430, 890), (330, 890), (400, 680)], fill=ink)
    d.line([(430, 450), (330, 590), (250, 560)], fill=ink, width=70, joint="curve")                     # arm
    d.line([(262, 640), (120 if not small else 130, 250)], fill=(238, 238, 232, 255), width=44 if small else 28)  # blade
    d.line([(236, 570), (276, 680)], fill=ink, width=48)
    d.ellipse((425, 290, 575, 440), fill=ink)
    d.polygon([(500, 170), (740, 370), (260, 370)], fill=straw)
    return im
frames = [draw(n <= 32).resize((n, n), Image.LANCZOS) for n in (256, 128, 64, 48, 32, 24, 16)]
frames[0].save(sys.argv[1], sizes=[f.size for f in frames], append_images=frames[1:])
sheet = Image.new("RGBA", (560, 270), (60, 60, 60, 255)); x = 4
for f in (frames[0], frames[2], frames[3], frames[4], frames[6]): sheet.paste(f, (x, 4), f); x += f.width + 10
sheet.save(sys.argv[2])
