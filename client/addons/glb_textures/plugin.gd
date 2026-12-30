@tool
extends EditorPlugin
# Imports every texture embedded in an assets/**/*.glb, and every paint, so that it stays compressed on the graphics
# card (issue #126).
#
# Only the .glb is committed; the PNGs Godot extracts from it and their .import sidecars are generated, so the
# settings cannot live in a sidecar. Left alone, a headless import keeps those PNGs lossless (RGBA8 on the
# GPU): Godot's own "used in 3D" detection only runs in a rendering editor.
#
# GDScript, not C#: editor plugins load before the first import, when a fresh clone has no C# assembly yet.

const Policy := preload("texture_policy.gd")
const ImportHook := preload("import_hook.gd")

var _hook: GLTFDocumentExtension


func _enter_tree() -> void:
	_hook = ImportHook.new()
	GLTFDocument.register_gltf_document_extension(_hook, true)
	# Checkouts imported before this plugin (or before a policy change): the GLBs themselves are unchanged, so
	# the hook never sees them. Rewriting a stale sidecar makes the scan that follows reimport that texture.
	_refresh_stale_sidecars("res://assets")


func _exit_tree() -> void:
	GLTFDocument.unregister_gltf_document_extension(_hook)
	_hook = null


func _refresh_stale_sidecars(dir: String) -> void:
	for sub in DirAccess.get_directories_at(dir):
		_refresh_stale_sidecars(dir.path_join(sub))
	for file in DirAccess.get_files_at(dir):
		if dir.get_file() == "paint" and file.get_extension().to_lower() == "png":
			Policy.apply_to_paint(dir.path_join(file))
		if file.get_extension().to_lower() != "glb":
			continue
		var glb := dir.path_join(file)
		if FileAccess.file_exists(glb + ".import"):
			var textures := Policy.textures_of(glb, Policy.read_glb_json(glb))
			var orphans := false
			for png: String in textures:
				if FileAccess.file_exists(png + ".import") and Policy.apply(png, textures[png]):
					orphans = orphans or not FileAccess.file_exists(png)
			# A stale texture whose .png is missing: a worktree set up from another one's import. Only the model
			# brings it back, so have all of that imported afresh.
			if orphans:
				for path: String in textures.keys() + [glb]:
					DirAccess.remove_absolute(path + ".import")
