extends SceneTree
## Generates / repairs .tscn and .tres resource IDs using Godot's own generator
## (Resource.generate_scene_unique_id, the same call the text scene saver uses).
##
## Normally invoked via GodotIds.ps1. Direct usage:
##   godot --headless --script GodotIds.gd -- new [--ext N | --sub Class] [--count K]
##   godot --headless --script GodotIds.gd -- fix <file>... [--id OLD]...
##
## new:  Prints fresh IDs. --ext N gives "N_xxxxx" (ext_resource style), --sub Class gives
##       "Class_xxxxx" (sub_resource style), neither gives the bare 5 character suffix.
## fix:  Rewrites resource IDs in each file, along with every ExtResource("...")/SubResource("...")
##       reference to them. With no --id, rewrites IDs that don't match Godot's format.
##       Each --id names an ID to rewrite regardless of format (for hand-written IDs that happen
##       to look valid, eg: "1_cmdui"). The ext_resource numeric prefix is kept.

var _header := RegEx.create_from_string('(?m)^\\[(ext|sub)_resource\\b[^\\]]*\\]')
var _attr_type := RegEx.create_from_string('\\btype="([^"]+)"')
var _attr_id := RegEx.create_from_string('\\bid="([^"]+)"')
var _godot_ext_id := RegEx.create_from_string('^(\\d+)_[a-z0-9]{5}$')


func _init() -> void:
	var args := OS.get_cmdline_user_args()
	var code := 0
	if args.is_empty():
		code = _fail("expected a command: new | fix")
	elif args[0] == "new":
		code = _cmd_new(args.slice(1))
	elif args[0] == "fix":
		code = _cmd_fix(args.slice(1))
	else:
		code = _fail("unknown command: " + args[0])
	quit(code)


func _cmd_new(args: PackedStringArray) -> int:
	var prefix := ""
	var count := 1
	var i := 0
	while i < args.size():
		match args[i]:
			"--ext":
				prefix = args[i + 1] + "_"
				i += 1
			"--sub":
				prefix = args[i + 1] + "_"
				i += 1
			"--count":
				count = args[i + 1].to_int()
				i += 1
			_:
				return _fail("unknown argument: " + args[i])
		i += 1

	var seen := {}
	while seen.size() < count:
		var id := prefix + Resource.generate_scene_unique_id()
		if not seen.has(id):
			seen[id] = true
			print(id)
	return 0


func _cmd_fix(args: PackedStringArray) -> int:
	var files: PackedStringArray = []
	var forced := {}
	var i := 0
	while i < args.size():
		if args[i] == "--id":
			forced[args[i + 1]] = true
			i += 1
		else:
			files.append(args[i])
		i += 1

	if files.is_empty():
		return _fail("fix: no files given")

	var code := 0
	for path in files:
		if _fix_file(path, forced) != 0:
			code = 1
	return code


func _fix_file(path: String, forced: Dictionary) -> int:
	var text := FileAccess.get_file_as_string(path)
	if text.is_empty():
		return _fail("could not read " + path)

	# Collect every existing ID first so replacements can't collide with anything in the file.
	var existing := {}
	var targets: Array[Dictionary] = []
	for m in _header.search_all(text):
		var header := m.get_string()
		var id_match := _attr_id.search(header)
		var type_match := _attr_type.search(header)
		if id_match == null or type_match == null:
			continue
		var id := id_match.get_string(1)
		existing[id] = true
		var is_ext := m.get_string(1) == "ext"
		var type := type_match.get_string(1)
		if forced.has(id) or not _is_godot_id(id, is_ext, type):
			targets.append({"id": id, "is_ext": is_ext, "type": type})

	if targets.is_empty():
		print("%s: nothing to fix" % path)
		return 0

	var renames := {}
	for t in targets:
		var prefix: String = t.type + "_"
		if t.is_ext:
			var num := RegEx.create_from_string('^(\\d+)_').search(t.id)
			prefix = (num.get_string(1) if num != null else "1") + "_"
		var new_id := ""
		while new_id.is_empty() or existing.has(new_id):
			new_id = prefix + Resource.generate_scene_unique_id()
		existing[new_id] = true
		renames[t.id] = {"new": new_id, "is_ext": t.is_ext}

	for old_id: String in renames:
		var r: Dictionary = renames[old_id]
		var kind := "ext" if r.is_ext else "sub"
		var func_name := "ExtResource" if r.is_ext else "SubResource"
		var escaped := _regex_escape(old_id)
		var header_re := RegEx.create_from_string('(?m)(^\\[%s_resource\\b[^\\]]*\\bid=")%s(")' % [kind, escaped])
		text = header_re.sub(text, "${1}%s${2}" % r.new)
		var ref_re := RegEx.create_from_string('(\\b%s\\(")%s("\\))' % [func_name, escaped])
		text = ref_re.sub(text, "${1}%s${2}" % r.new, true)
		print("%s: %s -> %s" % [path, old_id, r.new])

	var f := FileAccess.open(path, FileAccess.WRITE)
	if f == null:
		return _fail("could not write " + path)
	f.store_string(text)
	f.close()
	return 0


func _is_godot_id(id: String, is_ext: bool, type: String) -> bool:
	if is_ext:
		return _godot_ext_id.search(id) != null
	return id.begins_with(type + "_") and RegEx.create_from_string('^[a-z0-9]{5}$').search(id.substr(type.length() + 1)) != null


func _regex_escape(s: String) -> String:
	var out := ""
	for c in s:
		if "\\^$.|?*+()[]{}".contains(c):
			out += "\\"
		out += c
	return out


func _fail(message: String) -> int:
	printerr("GodotIds: " + message)
	return 1
