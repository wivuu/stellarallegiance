@tool
extends GLTFDocumentExtension
# Runs inside Godot's .glb import: writes each embedded texture's settings into its .import sidecar just
# BEFORE Godot extracts and imports it, so a clean import gets them right in one pass.

const Policy := preload("texture_policy.gd")

const ASSETS := "res://assets/"


func _import_preflight(state: GLTFState, _extensions: PackedStringArray) -> Error:
	if not _is_embedded_asset(state):
		return ERR_SKIP
	var textures := Policy.textures_of(_source(state), state.json)
	for file: String in textures:
		Policy.apply(file, textures[file])
	return OK


# Godot has now imported the textures. Its extracted-file naming is mirrored in Policy.textures_of, not exposed
# by the engine, so check it still matches: a silent mismatch would only show up as lost VRAM.
func _import_post_parse(state: GLTFState) -> Error:
	for file: String in Policy.textures_of(_source(state), state.json):
		if not FileAccess.file_exists(file):
			push_error("[glb_textures] expected Godot to extract %s; this texture is NOT VRAM-compressed" % file)
	return OK


func _is_embedded_asset(state: GLTFState) -> bool:
	return (
		_source(state).begins_with(ASSETS)
		and state.handle_binary_image_mode == GLTFState.HANDLE_BINARY_IMAGE_MODE_EXTRACT_TEXTURES
	)


func _source(state: GLTFState) -> String:
	return state.base_path.path_join(state.filename.get_basename() + ".glb")
