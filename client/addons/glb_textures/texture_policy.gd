@tool
extends RefCounted
# Which import settings each texture inside a .glb gets, chosen from the material slot that uses it.

enum Role { COLOR, EMISSION, DATA, NORMAL }

const EXTENSIONS := {"image/png": ".png", "image/jpeg": ".jpg", "image/webp": ".webp"}

# Basis Universal: compressed on the graphics card like BC7 / ASTC, because it is converted to those while loading.
# It imports about nine times faster and takes a quarter of the disk. The conversion costs a tenth of a second per
# 4K texture, on the loading thread. UASTC level 1 comes as close to the original as BC7; level 0 loses some of ORM,
# level 2 takes twice as long for very little.
const BASIS := {"compress/mode": 4, "compress/uastc_level": 1, "compress/normal_map": 2}

const COMMON := {
	"mipmaps/generate": true,
	"roughness/mode": 1, # Disabled: never derive roughness from a normal map
	"detect_3d/compress_to": 0, # Disabled: settled here, not by whichever editor renders it first
}
const BY_ROLE := {
	# Not BC1 / ETC2: half the size, but it shows: tinted 4x4 blocks on near-grey paint, and wrong contrast where
	# ORM's unrelated channels share a block.
	Role.COLOR: BASIS,
	Role.DATA: BASIS,
	# BC1 / ETC2 is enough for lit windows and strips on black.
	Role.EMISSION: {"compress/mode": 2, "compress/high_quality": false, "compress/normal_map": 2},
	# Two-channel BC5 / EAC RG11: the shader rebuilds Z. Better for normals than BC7 / ASTC at the same size.
	Role.NORMAL: {"compress/mode": 2, "compress/high_quality": false, "compress/normal_map": 1},
}


# {extracted texture path: Role} for every image embedded in the .glb.
static func textures_of(glb: String, json: Dictionary) -> Dictionary:
	var roles := _image_roles(json)
	var result := {}
	var used := {}
	var images: Array = json.get("images", [])
	for i in images.size():
		var image: Dictionary = images[i]
		# Same naming as GLTFDocument: <glb name>_<image name, or index>, made unique with the index.
		var name: String = str(image.get("name", "")).get_file().get_basename().validate_filename()
		if name.is_empty():
			name = str(i)
		while used.has(name):
			name += "_" + str(i)
		used[name] = true
		if image.has("bufferView"):
			var extension: String = EXTENSIONS.get(image.get("mimeType", ""), ".png")
			result[glb.get_basename() + "_" + name + extension] = roles.get(i, Role.COLOR)
	return result


# Writes the role's settings into the texture's .import sidecar, and returns whether that changed anything.
static func apply(file: String, role: Role) -> bool:
	var path := file + ".import"
	var config := ConfigFile.new()
	var generator := {"md5": ""}
	if FileAccess.file_exists(path):
		if config.load(path) != OK:
			return false
		generator = config.get_value("remap", "generator_parameters", {})
		if not generator.has("md5"):
			return false # not extracted from a .glb: someone's own texture, leave it alone
	if not _set_params(config, role):
		return false
	# Godot skips the import of an extracted texture whose recorded md5 still matches.
	generator["md5"] = ""
	config.set_value("remap", "importer", "texture")
	config.set_value("remap", "generator_parameters", generator)
	config.save(path)
	return true


# The same for a paint (ModelPaint), a texture that lies in the repo as a .png with its sidecar. Godot's own first
# guess for one is uncompressed.
static func apply_to_paint(file: String) -> void:
	var path := file + ".import"
	var config := ConfigFile.new()
	if FileAccess.file_exists(path) and config.load(path) != OK:
		return
	if _set_params(config, Role.COLOR):
		config.set_value("remap", "importer", "texture")
		config.save(path)


static func _set_params(config: ConfigFile, role: Role) -> bool:
	var wanted: Dictionary = COMMON.merged(BY_ROLE[role])
	var changed := false
	for key: String in wanted:
		if not config.has_section_key("params", key) or config.get_value("params", key) != wanted[key]:
			config.set_value("params", key, wanted[key])
			changed = true
	return changed


static func read_glb_json(glb: String) -> Dictionary:
	var file := FileAccess.open(glb, FileAccess.READ)
	if file == null or file.get_length() < 20 or file.get_32() != 0x46546C67: # "glTF"
		return {}
	file.seek(12)
	var length := file.get_32()
	file.seek(20)
	var json: Variant = JSON.parse_string(file.get_buffer(length).get_string_from_utf8())
	return json if json is Dictionary else {}


# A texture shared by slots of different roles is stored as COLOR, which every slot can read.
static func _image_roles(json: Dictionary) -> Dictionary:
	var roles := {}
	var textures: Array = json.get("textures", [])
	var claim := func(slot: Variant, role: Role) -> void:
		if not slot is Dictionary or not slot.has("index"):
			return
		var image: int = textures[int(slot["index"])].get("source", -1)
		roles[image] = role if roles.get(image, role) == role else Role.COLOR
	for material: Dictionary in json.get("materials", []):
		var pbr: Dictionary = material.get("pbrMetallicRoughness", {})
		claim.call(pbr.get("baseColorTexture"), Role.COLOR)
		claim.call(material.get("emissiveTexture"), Role.EMISSION)
		claim.call(pbr.get("metallicRoughnessTexture"), Role.DATA)
		claim.call(material.get("occlusionTexture"), Role.DATA)
		claim.call(material.get("normalTexture"), Role.NORMAL)
	return roles
