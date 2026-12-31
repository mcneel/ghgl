import Rhino.Noise;

// This runs once for each value of the longest list. Parameters are the inputs of the component,
// and the ones with "out" are its outputs. The last value of a shorter list is repeated.
void Main(float3 position, out float3 moved, float size = 1.0, float scale = 0.1)
{
  moved = position + Rhino::CurlNoise(position * scale) * size;
}
