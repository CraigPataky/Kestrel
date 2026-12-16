from PIL import Image

# Open the standard image
img = Image.open("icon.png")

# Save it as an icon file (supports multiple sizes)
img.save("icon.ico", format="ICO", sizes=[(16, 16), (32, 32), (48, 48), (64, 64)])