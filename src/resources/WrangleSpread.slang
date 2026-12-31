import Rhino.Neighbors;

// Push points away from each other. An "inout" parameter is an input and an output, and each
// iteration continues with the results of the one before it.
//   _neighbors_position - Finds all of the points that are close to a location
//   _index - The value that this is running for
void Main(inout float3 position, Rhino::NeighborGrid _neighbors_position, float _neighborRadius, uint _index)
{
  float3 push = float3(0, 0, 0);
  Rhino::NeighborQuery near = _neighbors_position.FindNeighbors(position, _neighborRadius);
  while (near.Next())
  {
    if (near.index != _index && near.distance > 0.0)
      push += (position - near.position) / near.distance * (_neighborRadius - near.distance);
  }
  position += push * 0.25;
}
