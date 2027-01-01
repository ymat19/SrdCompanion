# Xcode プロジェクトの隣にあるローカルの Swift Package を、UnityFramework にリンクする。wake-word.sh install が使う。
# 使い方: wake-word-link.rb <Unity-iPhone.xcodeproj> <パッケージのディレクトリの名前（製品の名前と同じ）>
require "xcodeproj"

path, name = ARGV
project = Xcodeproj::Project.open(path)
target = project.targets.find { |t| t.name == "UnityFramework" } or abort "UnityFramework が無い: #{path}"

reference = project.new(Xcodeproj::Project::Object::XCLocalSwiftPackageReference)
reference.relative_path = name
project.root_object.package_references << reference

product = project.new(Xcodeproj::Project::Object::XCSwiftPackageProductDependency)
product.product_name = name
target.package_product_dependencies << product

file = project.new(Xcodeproj::Project::Object::PBXBuildFile)
file.product_ref = product
target.frameworks_build_phase.files << file

project.save
puts "UnityFramework に、ローカルの Swift Package の #{name} をリンクした"
