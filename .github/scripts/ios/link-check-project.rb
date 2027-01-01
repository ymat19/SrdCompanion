# link-check.sh が使う、最小の Xcode プロジェクトを作る。Unity がエクスポートするプロジェクトと同じく、アプリ（Unity-iPhone）が、
# 動的フレームワーク（UnityFramework）を埋め込み、Swift Package は UnityFramework にリンクする。
# 使い方: link-check-project.rb <作業ディレクトリ> <iOS の最低バージョン> <XcodePostprocess.cs>
require "xcodeproj"

work, ios, postprocess = ARGV
url, version = File.read(postprocess, encoding: "UTF-8").match(/AddRemotePackageReferenceAtVersion\("([^"]+sherpa-onnx[^"]*)", "([^"]+)"\)/)&.captures
abort "XcodePostprocess.cs から、sherpa-onnx のバージョンを読み取れなかった" unless version

project = Xcodeproj::Project.new(File.join(work, "Unity-iPhone.xcodeproj"))
framework = project.new_target(:framework, "UnityFramework", :ios, ios)
app = project.new_target(:application, "Unity-iPhone", :ios, ios)
[framework, app].each do |target|
  target.build_configurations.each do |config|
    config.build_settings.merge!(
      "SWIFT_VERSION" => "5.0", "GENERATE_INFOPLIST_FILE" => "YES", "PRODUCT_NAME" => target.name,
      "PRODUCT_BUNDLE_IDENTIFIER" => target == app ? "com.example.linkcheck" : "com.example.linkcheck.framework",
      "LD_RUNPATH_SEARCH_PATHS" => "$(inherited) @executable_path/Frameworks", "ONLY_ACTIVE_ARCH" => "YES"
    )
  end
end

framework.source_build_phase.add_file_reference(project.main_group.new_file("Framework/LinkCheck.swift"))
app.source_build_phase.add_file_reference(project.main_group.new_file("App/main.swift"))
Dir.children(File.join(work, "App/Resources")).sort.each do |name|
  app.resources_build_phase.add_file_reference(project.main_group.new_file("App/Resources/#{name}"))
end
app.add_dependency(framework)
app.frameworks_build_phase.add_file_reference(framework.product_reference)
embed = app.new_copy_files_build_phase("Embed Frameworks")
embed.symbol_dst_subfolder_spec = :frameworks
embed.add_file_reference(framework.product_reference)

package = project.new(Xcodeproj::Project::Object::XCRemoteSwiftPackageReference)
package.repositoryURL = url
package.requirement = { "kind" => "exactVersion", "version" => version }
project.root_object.package_references << package
product = project.new(Xcodeproj::Project::Object::XCSwiftPackageProductDependency)
product.product_name = "sherpa-onnx"
product.package = package
framework.package_product_dependencies << product
file = project.new(Xcodeproj::Project::Object::PBXBuildFile)
file.product_ref = product
framework.frameworks_build_phase.files << file

project.save
