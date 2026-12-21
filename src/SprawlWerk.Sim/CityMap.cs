namespace SprawlWerk.Sim;

/// <summary>A fixed-size grid of tiles, stored row-major in one array.</summary>
public sealed class CityMap
{
    private readonly Tile[] _tiles;

    public int Width { get; }
    public int Height { get; }

    public CityMap(int width, int height)
    {
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
        Width = width;
        Height = height;
        _tiles = new Tile[width * height];
    }

    public bool InBounds(int x, int y) => x >= 0 && y >= 0 && x < Width && y < Height;

    /// <summary>Direct access by reference, so callers can mutate in place.</summary>
    public ref Tile this[int x, int y]
    {
        get
        {
            if (!InBounds(x, y))
                throw new ArgumentOutOfRangeException($"({x},{y}) is outside a {Width}x{Height} map");
            return ref _tiles[y * Width + x];
        }
    }

    /// <summary>The four edge-adjacent neighbours that are on the map.</summary>
    public NeighbourEnumerator Neighbours(int x, int y) => new(this, x, y);

    /// <summary>Allocation-free enumeration of a tile's on-map edge neighbours.</summary>
    public struct NeighbourEnumerator : IEnumerable<(int X, int Y)>
    {
        private readonly CityMap _map;
        private readonly int _x;
        private readonly int _y;
        private int _step;

        internal NeighbourEnumerator(CityMap map, int x, int y)
        {
            _map = map;
            _x = x;
            _y = y;
            _step = -1;
        }

        public (int X, int Y) Current
        {
            get
            {
                if (_step < 0 || _step > 3)
                    throw new InvalidOperationException("The enumerator has not been advanced to an element.");
                switch (_step)
                {
                    case 0: return (_x + 1, _y);
                    case 1: return (_x - 1, _y);
                    case 2: return (_x, _y + 1);
                    default: return (_x, _y - 1);
                }
            }
        }

        public bool MoveNext()
        {
            while (true)
            {
                _step++;
                switch (_step)
                {
                    case 0: if (_map.InBounds(_x + 1, _y)) return true; break;
                    case 1: if (_map.InBounds(_x - 1, _y)) return true; break;
                    case 2: if (_map.InBounds(_x, _y + 1)) return true; break;
                    case 3: return _map.InBounds(_x, _y - 1);
                    default: return false;
                }
            }
        }

        public NeighbourEnumerator GetEnumerator() => this;
    }
}
