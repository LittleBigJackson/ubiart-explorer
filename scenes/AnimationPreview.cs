
using Godot;

public partial class AnimationPreview : Node3D
{
	private Camera3D _camera;
	private DirectionalLight3D _light;
	private MeshInstance3D _characterMesh;

	public override void _Ready()
	{
		_camera = GetNode<Camera3D>("Camera3D");
		_light = GetNode<DirectionalLight3D>("DirectionalLight3D");
		_characterMesh = GetNode<MeshInstance3D>("CharacterMesh");

		_camera.Position = new Vector3(0, 0, 5);
		_camera.Current = true;

		_light.RotationDegrees = new Vector3(-35, -25, 0);

		GD.Print("Animation preview scene initialized.");
	}

	public void SetPreviewMesh(Mesh mesh)
	{
		_characterMesh.Mesh = mesh;

		GD.Print("Preview mesh assigned. Surfaces: ", mesh.GetSurfaceCount());

		GD.Print("========== ANIMATION PREVIEW DEBUG ==========");
		GD.Print("Mesh assigned: ", _characterMesh.Mesh != null);
		GD.Print("Surface count: ", mesh.GetSurfaceCount());
		GD.Print("Mesh visible: ", _characterMesh.Visible);
		GD.Print("Camera current: ", _camera.Current);
		GD.Print("Camera position: ", _camera.GlobalPosition);
		GD.Print("Camera forward: ", -_camera.GlobalBasis.Z);
		GD.Print("Mesh position: ", _characterMesh.GlobalPosition);
		GD.Print("Mesh visible in tree: ", _characterMesh.IsVisibleInTree());
		GD.Print("=============================================");
	}

	public void ClearPreview()
	{
		_characterMesh.Mesh = null;
		GD.Print("Preview mesh cleared.");
	}
}
