import Rhino.Neighbors;
import Rhino.Mesh;

// Particles that fall on a closed mesh and push each other away. Use _iterations to go to a later time.
void Main(
  inout float3 position,
  inout float3 velocity,
  Rhino::Mesh obstacle,
  Rhino::NeighborGrid _neighbors_position,
  uint _index,
  float _neighborRadius,
  float seconds = 0.02)
{
  float3 push = float3(0, 0, 0);
  Rhino::NeighborQuery near = _neighbors_position.FindNeighbors(position, _neighborRadius);
  while (near.Next())
  {
    if (near.index != _index && near.distance > 0.0)
      push += (position - near.position) / near.distance * (1.0 - near.distance / _neighborRadius);
  }

  velocity = velocity * 0.99 + (push * 60.0 - float3(0, 0, 9.8)) * seconds;
  float3 travel = velocity * seconds;

  // Do not go through the mesh in one step
  Rhino::MeshPoint hit = obstacle.Raycast(position, travel, length(travel));
  if (hit.isFound && dot(travel, hit.normal) < 0.0)
  {
    position = hit.position + hit.normal * 0.001;
    velocity -= dot(velocity, hit.normal) * hit.normal;
  }
  else
  {
    position += travel;
  }

  // Particles can also start inside, or get pushed in
  Rhino::MeshPoint surface = obstacle.ClosestPoint(position, _neighborRadius);
  if (surface.isInside)
    position = surface.position;
}
